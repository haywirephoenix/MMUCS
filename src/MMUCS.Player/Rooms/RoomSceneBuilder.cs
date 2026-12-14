using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using SkiaSharp;
using MMUCS.Runtime.Scripts;

namespace MMUCS.Player.Rooms;

/// <summary>
/// Builds <see cref="RoomScene"/>s from a room and its objects' states, as the engine draws it: an object is
/// drawn while its state isn't 0 and shows image <i>state</i> (ScummVM <c>drawRoomObjects</c>), in the palette
/// the game shows it in, in the room's draw order; the z-planes are the room's with the drawn objects' over
/// them. The images come from Core's caches and are shared through <see cref="SkiaImages"/>, so the garbage
/// collector frees them; the Room viewer, which frees its own, uses the same rules through the static helpers.
/// </summary>
public static class RoomSceneBuilder
{
    /// <summary>
    /// The room with each object in <paramref name="stateOf"/>'s state, and <paramref name="actors"/>.
    /// <paramref name="include"/> can leave objects out (null draws every object whose state isn't 0).
    /// </summary>
    public static async Task<RoomScene> BuildAsync(RoomModel room, Func<RoomObject, int> stateOf, IEnumerable<SceneActor> actors = null,
        Func<RoomObject, bool> include = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(room);
        SKImage background = null;
        if (room.Width > 0)
        {
            var bg = await ScummBackgroundCache.GetCachedBackgroundAsync(BackgroundCacheId(room), room.Rmhd, room.Room, cacheDisabled: false, 0, token);
            background = SkiaImages.Of(bg.ExecutedImage);
        }

        var shown = Shown(room, stateOf, include);
        var objects = new List<SceneObject>(shown.Count);
        foreach (var (obj, image) in shown)
        {
            token.ThrowIfCancellationRequested();
            var rgba = await ObjectImageAsync(room, obj, image, token);
            if (rgba != null) objects.Add(new SceneObject(obj, SkiaImages.Of(rgba), obj.X, obj.Y));
        }

        var planes = RoomScene.Planes(room, shown);
        return new RoomScene
        {
            Width = room.Width, Height = room.Height,
            Background = background,
            Objects = objects,
            Actors = actors?.ToList() ?? [],
            ZMasks = [.. planes.Select(p => RoomScene.MaskImage(p, room.Width, room.Height))],
        };
    }

    /// <summary>
    /// The room with each object in <paramref name="stateOf"/>'s state, in palette indices, to be coloured with
    /// the screen's palette (<see cref="IndexedRoom.Colour"/>), as the game shows it. An image <paramref name="mods"/>
    /// has for an object is drawn in place of the game's (or over it, for a <c>"base": "game"</c> one), where the mod puts it, its shadow darkened by
    /// <paramref name="shadowTables"/> (the game's, <c>ScreenPalette.ShadowFactors</c>; null: COMI's usual ones).
    /// A hi-res mod's (<paramref name="hiRes"/>) background or object image is drawn in place of the game's at its
    /// resolution, before any palette mod's.
    /// </summary>
    public static async Task<IndexedRoom> BuildIndexedAsync(RoomModel room, Func<RoomObject, int> stateOf,
        Func<RoomObject, bool> include = null, ObjectImageMods mods = null, byte[] shadowTables = null,
        HiResMods hiRes = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(room);
        // A hi-res mod's pictures, decoded off the caller's thread and all at once (a wide room's background takes a few
        // hundred ms; one after another, its objects' added theirs), while the game's own images are read.
        var hiResBackgroundLoad = room.Width > 0 && hiRes?.Background(room) is { } hb ? Task.Run(() => HiResImages.Get(hb.File), token) : null;
        var shown = Shown(room, stateOf, include);
        var placed = new List<(RoomObject Object, int Frame, HiResMods.Image HiRes, Task<SKImage> Load)>(shown.Count);
        foreach (var (obj, image) in shown)
        {
            if (obj.ImageCount <= 0 || !ObimDecoders.TryGetObimInfo(obj.Block, out var info)) continue;
            int frame = Math.Clamp(image, 0, Math.Max(0, (info.TotalFrames > 0 ? info.TotalFrames : 1) - 1));
            var ho = hiRes?.Object(room, obj, frame);
            placed.Add((obj, frame, ho, ho != null ? Task.Run(() => HiResImages.Get(ho.File), token) : null));
        }

        IndexedSurface background = null;
        if (room.Width > 0)
            background = (await ScummBackgroundCache.GetCachedBackgroundAsync(BackgroundCacheId(room), room.Rmhd, room.Room, cacheDisabled: false, 0, token)).Surface;
        SKImage hiResBackground = null;
        if (hiResBackgroundLoad != null)
        {
            var picture = await hiResBackgroundLoad;
            if (background != null) hiResBackground = picture;
        }

        var objects = new List<IndexedObject>(placed.Count);
        foreach (var (obj, frame, ho, load) in placed)
        {
            token.ThrowIfCancellationRequested();
            var result = await ObimCache.GetCachedObimAsync(obj.Block, frame, PaletteOf(room, obj), bakeImage: false, token);
            if (result.Surface == null) continue;
            int transparent = ObimCache.GetTransparentIndex(room.Room, obj.Block, frame);
            if (load != null && await load is { } hoPicture)
                objects.Add(new IndexedObject(obj, result.Surface, transparent, ho.X ?? obj.X, ho.Y ?? obj.Y, hoPicture, ho.Scale,
                    ObimCache.ExtractPaletteContext(room.Room, PaletteOf(room, obj)).rawBytes));
            else if (mods?.Find(room, obj, frame) is { } modded &&
                mods.Drawn(modded, result.Surface, obj.X, obj.Y, ObimCache.ExtractPaletteContext(room.Room, PaletteOf(room, obj)).rawBytes, transparent,
                    background, shadowTables) is var (surface, mx, my))
                objects.Add(new IndexedObject(obj, surface, transparent, mx, my));
            else
                objects.Add(new IndexedObject(obj, result.Surface, transparent, obj.X, obj.Y));
        }

        var planes = RoomScene.Planes(room, shown);
        var secondHalf = hiResBackground != null ? RoomDecoders.SecondHalf(room.Room) : null;
        return new IndexedRoom
        {
            Width = room.Width, Height = room.Height,
            Background = background,
            Objects = objects,
            ZMasks = [.. planes.Select(p => RoomScene.MaskImage(p, room.Width, room.Height))],
            HiResBackground = hiResBackground,
            Palette = hiResBackground != null ? ObimCache.ExtractPaletteContext(room.Room, 0).rawBytes : null,
            SecondPalette = secondHalf?.Palette,
            SecondPaletteX = secondHalf?.FromX ?? int.MaxValue,
        };
    }

    /// <summary>The objects drawn, in draw order, each with the image (from 0) its state shows: state 0 isn't drawn.</summary>
    public static List<(RoomObject Object, int Image)> Shown(RoomModel room, Func<RoomObject, int> stateOf, Func<RoomObject, bool> include = null)
    {
        var shown = new List<(RoomObject, int)>();
        foreach (var obj in room.InDrawOrder(room.Objects))
        {
            int state = stateOf(obj);
            if (state == 0 || obj.ImageCount <= 0 || include?.Invoke(obj) == false) continue;
            shown.Add((obj, RoomObjectStates.FrameFor(state, obj.ImageCount)));
        }
        return shown;
    }

    /// <summary>An object's image <paramref name="image"/> (from 0) in the palette the game shows it in, or null.</summary>
    public static async Task<RgbaImage> ObjectImageAsync(RoomModel room, RoomObject obj, int image, CancellationToken token = default)
    {
        if (obj.ImageCount <= 0 || !ObimDecoders.TryGetObimInfo(obj.Block, out var info)) return null;
        int frame = Math.Clamp(image, 0, Math.Max(0, (info.TotalFrames > 0 ? info.TotalFrames : 1) - 1));
        var result = await ObimCache.GetCachedObimAsync(obj.Block, frame, PaletteOf(room, obj), bakeImage: true, token);
        return result.ExecutedImage;
    }

    /// <summary>
    /// The palette an object is shown in: SCUMM v8 has no per-object palette, the game switches the room's
    /// palette from scripts before it shows one (<see cref="RoomPalettes"/>).
    /// </summary>
    public static int PaletteOf(RoomModel room, RoomObject obj) =>
        room == null ? 0 : Math.Clamp(RoomPalettes.For(room.Lflf).Object(room, obj), 0, Math.Max(0, room.PaletteCount - 1));

    /// <summary>The background cache's key: rooms can be in more than one file (per-disc copies), so the file counts too.</summary>
    public static int BackgroundCacheId(RoomModel room) =>
        (int)StableHash.Of(room.Room.SourceKey, room.RoomNo > 0 ? room.RoomNo : room.Room.Offset);

    /// <summary>
    /// An actor's frame as the engine draws it (each cel scaled on its own with SCUMM's scale table, so it's
    /// drawn at full size), placed by its position and origin, or null when it draws nothing.
    /// </summary>
    public static (RgbaImage Image, int X, int Y)? ActorFrame(RoomActor actor, CancellationToken token = default)
    {
        if (!actor.CanDraw) return null;
        lock (actor.Data)
        {
            AkosParser.UpdatePaletteOnly(actor.Data, actor.Akos, actor.Data.DefaultPaletteIndex);
            var rgba = AkosFrames.RenderScaled(actor.Data, actor.Frame, actor.Scale, out int ox, out int oy, actor.Mirrored, token: token);
            return rgba == null ? null : (rgba, actor.X - ox, actor.DrawY - oy);
        }
    }

    /// <summary>
    /// A costume frame as the engine draws it (each cel scaled on its own with SCUMM's scale table), with
    /// where the actor's origin is in it, or null when it draws nothing. With <paramref name="screen"/> (the
    /// colours on the screen) it's in those, through the actor's <paramref name="remap"/>, as the game draws
    /// it; without, in the costume's room's palette. With <paramref name="shadow"/> its shadow colours draw
    /// as that says (in mode 3, into its layer).
    /// </summary>
    /// <remarks>With <paramref name="hiRes"/> the picture leaves out what the frame's hi-res mod cels cover (<see cref="HiResFrame"/> draws them).</remarks>
    public static (RgbaImage Image, int OriginX, int OriginY)? CostumeFrame(AkosData data, ScummBlock akos, AkosFrame frame, int scale, bool mirrored,
        byte[] screen = null, int[] remap = null, AkosShadow shadow = null, bool hiRes = false, CancellationToken token = default,
        Func<int, byte[]> buffer = null)
    {
        if (frame is not { IsEmpty: false }) return null;
        lock (data)
        {
            if (screen == null) AkosParser.UpdatePaletteOnly(data, akos, data.DefaultPaletteIndex);
            var rgba = AkosFrames.RenderScaled(data, frame, scale, out int ox, out int oy, mirrored, screen, remap, shadow, hiRes, token: token, buffer: buffer);
            return rgba == null ? null : (rgba, ox, oy);
        }
    }

    /// <summary>
    /// The hi-res mod cels' layer of a costume frame (<see cref="AkosFrames.HiResPlan"/>), over its picture of
    /// <paramref name="width"/>×<paramref name="height"/> with the origin at <paramref name="originX"/>,<paramref name="originY"/>
    /// (made by <see cref="CostumeFrame"/> with hiRes), or null when the frame draws none.
    /// </summary>
    public static HiResActor HiResFrame(AkosData data, AkosFrame frame, int scale, bool mirrored, int[] remap, bool shadowLayer,
        int width, int height, int originX, int originY, int actorScale = 255)
    {
        var plan = HiResPlanFor(data, frame, scale, mirrored, remap, shadowLayer);
        return plan == null ? null : HiResActor.Build(plan, width, height, originX, originY, actorScale);
    }

    /// <summary>
    /// The actors the interpreter drew (<see cref="ActorTable.Pictures"/>, back to front) as scene actors, in
    /// a room with <paramref name="planes"/> z-planes (the walk box's plane stays within them, as the engine
    /// keeps it). <paramref name="cache"/> keeps rendered frames by <see cref="ActorPicture.Key"/>, so it's for one
    /// <paramref name="screen"/> palette (the colours on the screen; null: each costume's room's palette).
    /// With <paramref name="shadowFactors"/> (<see cref="ScreenPalette.ShadowFactors"/>) an actor's shadow
    /// colours draw by its shadow mode: in mode 3, as a layer the scene multiplies onto what's under it, or, for
    /// a table that brightens (<paramref name="shadowGains"/>, <see cref="ScreenPalette.ShadowGains"/>), a light layer it dodges on.
    /// With <paramref name="indexed"/> the frames are index images (<see cref="PaletteImages"/>), for a scene with a
    /// <see cref="RoomScene.Palette"/>: they don't change with the colours, so the cache holds for any palette. Their hi-res
    /// mod cels (<see cref="AkosModCel.HiRes"/>) are drawn at their resolution then (<see cref="HiResActor"/>, tinted by the
    /// palette as it's drawn); without, the cels as they are in game pixels. With <paramref name="loading"/> an actor whose
    /// hi-res cels aren't loaded yet isn't waited for: it's drawn from its cels in game pixels (whole, not cached) and counted
    /// there, its cels loading on a worker (<see cref="HiResImages.TryCel"/>); so is one whose costume's mod cels are still
    /// being read (<see cref="Costume.ModsPending"/>). An actor scaled below <paramref name="hiResMinScale"/> (of 255) is drawn
    /// from its cels in game pixels too, its hi-res cels left out: small, they show little of their detail for what they cost.
    /// </summary>
    public static List<SceneActor> SceneActors(IReadOnlyList<ActorPicture> pictures, int planes,
        Dictionary<string, ActorImage> cache = null, double slide = 1, byte[] screen = null, byte[] shadowFactors = null, bool indexed = false, byte[] shadowGains = null,
        bool fullSize = false, System.Runtime.CompilerServices.StrongBox<int> loading = null, ActorFrames frames = null, Action<int, string> trace = null,
        bool renderMissing = true, SKRect? view = null, int hiResMinScale = 0, byte[] shadowRanges = null)
    {
        if (indexed) screen = PaletteImages.IndexScreen;
        var list = new List<SceneActor>(pictures.Count);
        for (int i = 0; i < pictures.Count; i++)
        {
            var p = pictures[i];
            // An actor off the screen (out of view, in room pixels) isn't drawn, nor its frames rendered as it animates there
            // (four of room 14's seven, by the fort, while the camera's on the beach); once it's been shown, that is: one never
            // drawn yet has its frame made, to stand in on a worker's next as it comes into view.
            if (view is { } seen && !InView(p, seen) && (frames == null || frames.ShownAt(p.Actor) != null)) continue;
            // fullSize (smooth scaling): rendered at 100% and scaled as it's drawn, without the engine's scale table's skipped rows.
            // The key's suffix made once for the tables as they are, the key once for the picture (not each capture).
            int renderScale = fullSize ? 255 : p.Scale;
            var data = p.Costume.Data;
            // Below hiResMinScale a mod's hi-res cels aren't drawn: the game's own, kept apart (the same frame's key can be the same).
            bool hiRes = indexed && data.ModCels != null && p.Scale >= hiResMinScale;
            string key = p.KeyWith(p.ShadowMode == 3 && shadowFactors != null ? ShadowSuffix(shadowFactors, shadowGains, fullSize) : fullSize ? ":full" : null,
                fullSize ? FullSizeKeyScale(hiRes ? data.ModCels : null, p.Scale) : p.Scale);
            if (indexed && data.ModCels != null && !hiRes) key += ":game";
            ActorImage image = null;
            bool standIn = false; // the actor drawn in its last frame (maybe of the costume before) while this one's on its way
            if (p.Costume.ModsPending)
            {
                // The costume's mod cels are being read: the actor's last frame for a moment (a costume just put on), else
                // the game's cels, kept apart, as the modded costume's frames can have the same key.
                if (loading != null) loading.Value++;
                if (StandIn(frames, p) is { } last) (image, standIn) = (last, true);
                else if (!key.EndsWith(":game")) key += ":game";
                trace?.Invoke(p.Actor, $"costume {p.Costume.Number}: its mods being read, {(standIn ? "last frame" : "game cels")}");
            }
            if (image == null && !Kept(key, out image))
            {
                if (hiRes && loading != null && HiResPlanFor(data, p.Frame, renderScale, p.Mirrored, p.Remap, p.ShadowMode == 3 && shadowFactors != null) is { } plan &&
                    !CelsLoaded(plan, p.Scale))
                {
                    // While its hi-res cels load the actor stays in its last frame (rendering on workers), else the frame is drawn
                    // from the mod's cels in game pixels, whole (not with holes where the hi-res cels go); again once they're in.
                    loading.Value++;
                    if (StandIn(frames, p) is { } last) (image, standIn) = (last, true);
                    hiRes = false;
                    key += ":low";
                    trace?.Invoke(p.Actor, $"costume {p.Costume.Number}: cels loading, {(standIn ? "last frame" : "low-res")}");
                }
                if (image == null && !Kept(key, out image))
                {
                    if (StandIn(frames, p) is { } last)
                    {
                        // On a worker; meanwhile the actor's last frame where it is now.
                        frames.Render(key, Renderer(p, data, renderScale, screen, shadowFactors, shadowGains, hiRes));
                        (image, standIn) = (last, true);
                        trace?.Invoke(p.Actor, $"costume {p.Costume.Number}: rendering, last frame (at {p.X},{p.Y} from {p.FromX},{p.FromY}, scale {p.Scale}, origin {last.OriginX},{last.OriginY})");
                    }
                    else if (!renderMissing && frames != null)
                    {
                        // A room held black as it's entered: on a worker too, the room held till it's in (counted in loading).
                        frames.Render(key, Renderer(p, data, renderScale, screen, shadowFactors, shadowGains, hiRes));
                        if (loading != null) loading.Value++;
                        trace?.Invoke(p.Actor, $"costume {p.Costume.Number}: rendering, room held");
                        continue;
                    }
                    else
                    {
                        // Nothing to stand in (an actor just shown, or long in a costume just put on): rendered here, never left out.
                        image = RenderActor(p, data, renderScale, screen, shadowFactors, shadowGains, hiRes);
                        if (frames != null) frames.Add(key, image);
                        else cache?[key] = image;
                        if (frames != null) trace?.Invoke(p.Actor, $"costume {p.Costume.Number}: rendered in the capture");
                    }
                }
            }
            if (image == null)
            {
                frames?.Shown(p.Actor, p.Costume.Number, null);
                continue;
            }
            // A frame just in whose own pictures (its picture, shade, hi-res indices and base, as well as its cels) aren't on the
            // GPU yet: the last frame meanwhile, while they go up between frames. Drawn at once, they went up in the frame
            // drawing it, behind the GPU work queued before them: room 13's map (a 632×377 frame, a new one every 5 jiffies)
            // drew in 30–40 ms on a first visit, the mouse sticking, where sent ahead they go up in 2–4 ms.
            if (!standIn && frames != null && frames.ShownAt(p.Actor) is { } before && before.Costume == p.Costume.Number &&
                StandIn(frames, p) is { } shown && !ReferenceEquals(shown, image) && !image.Up())
            {
                (image, standIn) = (shown, true);
                trace?.Invoke(p.Actor, $"costume {p.Costume.Number}: its pictures going up, last frame");
            }
            int plane = p.FromBox ? Math.Min(p.ZPlane, planes) : p.ZPlane;
            var (x, y) = Slid(p, slide);
            // The picture is rendered at this frame's scale; sliding, it's drawn larger or smaller about the actor's
            // origin (its feet) by how far its scale has to go from the last frame's, so it grows as smoothly as it moves.
            float slid = SlidScale(p, slide), s = slid * p.Scale / renderScale;
            // Its picture's top left from the origin, and its scale across and down.
            float left = -image.OriginX * s, top = -image.OriginY * s, across = s, down = s;
            if (standIn && frames.ShownAt(p.Actor) is { } shownAt)
            {
                // A stand-in as it was drawn, which its picture was rendered for: not this frame's, whose costume can differ.
                // One of the costume before stays where it was too, as the new costume's place can be another (a costume
                // drawn from the room's middle), and so does one put further than it slides: the scripts placed the actor
                // for its new frame (room 51's swordfight puts each fighter 49-213 px over as a move starts, the frames
                // drawn back from there, so the last pose jumped over and back as each new one's cels came in). In the
                // same costume, a step or so away (walking), it goes where the actor is now.
                (left, top, across, down) = (shownAt.Left, shownAt.Top, shownAt.Scale, shownAt.ScaleY);
                if (shownAt.Costume != p.Costume.Number || Math.Abs(x - shownAt.X) > MaxSlide || Math.Abs(y - shownAt.Y) > MaxSlide)
                    (x, y) = (shownAt.X, shownAt.Y);
            }
            // Rendered at full size and scaled smoothly: over the engine's picture at this scale (about the origin as it slides),
            // not scaled about the origin, so an actor made of pieces (a boat in three costumes in room 10) meets as the engine's do.
            // Not one the walk boxes scale: its scale changes as it walks, and fitted to the engine's whole pixels at each it jitters.
            else if (!standIn && !p.BoxScaled && renderScale != p.Scale && image.Width > 0 &&
                AkosFrames.DrawnBounds(data, p.Frame, renderScale, p.Mirrored) is var (fl, ft, fr, fb) &&
                fr - fl == image.Width && fb - ft == image.Height &&
                EngineFit(data, p.Frame, p.Scale, renderScale, p.Mirrored, (fl, ft, fr, fb)) is var (ax, bx, ay, by))
                (left, top, across, down) = ((ax * fl + bx) * slid, (ay * ft + by) * slid, ax * slid, ay * slid);
            frames?.Shown(p.Actor, p.Costume.Number, image, standIn, x, y, left, top, across, down);
            list.Add(new SceneActor(image.Image, x + left, y + top, across, plane, i, p.Actor, image.Shadow, image.Light, image.HiRes, down,
                image.ShadowArea, image.LightArea) { ShadowRange = image.Shadow == null ? null : ShadowRange(image.ShadowTables, shadowRanges) });
        }
        return list;

        bool Kept(string key, out ActorImage image)
        {
            image = null;
            return frames != null ? frames.TryGet(key, out image) : cache != null && cache.TryGetValue(key, out image);
        }
    }

    /// <summary>
    /// The colours under it that a shade in <paramref name="tables"/> changes (<see cref="SceneActor.ShadowRange"/>), from the
    /// tables' <paramref name="ranges"/> (<see cref="ScreenPalette.ShadowRanges"/>): null for all of them, or when the tables
    /// change different ones (none of the game's shades mix those).
    /// </summary>
    internal static (int Start, int End)? ShadowRange(int tables, byte[] ranges)
    {
        if (tables == 0 || ranges == null) return null;
        (int Start, int End)? range = null;
        for (int t = 0; t < 8 && t * 2 + 1 < ranges.Length; t++)
        {
            if ((tables & 1 << t) == 0) continue;
            var r = (ranges[t * 2], ranges[t * 2 + 1]);
            if (range != null && range != r) return null;
            range = r;
        }
        return range is (0, 255) ? null : range;
    }

    /// <summary>
    /// What a frame rendered at full size is keyed by in place of its actor's scale: its pixels are the same at every scale,
    /// but for the size its hi-res cels are kept at (<see cref="HiResImages.LevelFor"/>), one for each of
    /// <paramref name="cels"/>' scales. An actor walking towards the camera (room 15's Guybrush, his scale changing each step)
    /// rendered a frame at each; now once at each level.
    /// </summary>
    private static int FullSizeKeyScale(IReadOnlyDictionary<int, AkosModCel> cels, int scale)
    {
        if (cels == null) return -1;
        var scales = CelScales.GetValue(cels, static c =>
        {
            var found = new List<int>();
            foreach (var (_, cel) in c)
                if (cel.HiRes is { } h && !found.Contains(h.Scale)) found.Add(h.Scale);
            return [.. found];
        });
        if (scales.Length > 10) return scale; // more than fit three bits each: keyed by the scale
        int levels = 0;
        for (int i = 0; i < scales.Length; i++) levels |= HiResImages.LevelFor(scales[i], scale) << (3 * i);
        return -1 - levels; // below every scale an actor can have
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyDictionary<int, AkosModCel>, int[]> CelScales = [];

    /// <summary>Whether any of <paramref name="p"/>'s frame, where it's drawn now or was last frame (it slides between), is in <paramref name="view"/>.</summary>
    internal static bool InView(ActorPicture p, SKRect view)
    {
        if (p.Frame is not { IsEmpty: false } frame || p.Costume?.Data is not { } data) return true;
        var (l, t, r, b) = frame.Bounds;
        float f = AkosFrames.DrawnScale(data, p.Scale) / 255f;
        float left = (p.Mirrored ? -r : l) * f, right = (p.Mirrored ? -l : r) * f;
        return Math.Max(p.X, p.FromX) + right >= view.Left && Math.Min(p.X, p.FromX) + left <= view.Right &&
            Math.Max(p.Y, p.FromY) + b * f >= view.Top && Math.Min(p.Y, p.FromY) + t * f <= view.Bottom;
    }

    /// <summary>
    /// The key suffix for a frame drawn in the shadow tables <paramref name="factors"/> and <paramref name="gains"/> (the same
    /// string while they're the same, so a picture's key made with it is kept: <see cref="ActorPicture.KeyWith"/>).
    /// </summary>
    private static string ShadowSuffix(byte[] factors, byte[] gains, bool fullSize)
    {
        var kept = _shadowSuffix;
        if (kept == null || !factors.AsSpan().SequenceEqual(kept.Factors) || !(gains ?? []).AsSpan().SequenceEqual(kept.Gains))
        {
            string suffix = ":" + Convert.ToHexString(factors) + (gains == null ? "" : ":" + Convert.ToHexString(gains));
            _shadowSuffix = kept = new ShadowKeys([.. factors], gains == null ? [] : [.. gains], suffix, suffix + ":full");
        }
        return fullSize ? kept.FullSize : kept.Suffix;
    }

    private sealed record ShadowKeys(byte[] Factors, byte[] Gains, string Suffix, string FullSize);

    [ThreadStatic] private static ShadowKeys _shadowSuffix;

    /// <summary>
    /// <see cref="RenderActor"/> to run on a worker after the engine has moved on: with the shadow tables as they are now,
    /// not as it leaves them. A closure made only for a frame to render (a local function capturing the loop's variables
    /// made one for every actor every capture).
    /// </summary>
    private static Func<ActorImage> Renderer(ActorPicture p, AkosData data, int scale, byte[] screen, byte[] shadowFactors, byte[] shadowGains, bool hiRes)
    {
        var (factors, gains) = (shadowFactors?.ToArray(), shadowGains?.ToArray());
        return () => RenderActor(p, data, scale, screen, factors, gains, hiRes);
    }

    /// <summary>An actor's frame rendered (in indices for a scene with a palette), with its shadow and light layers and its hi-res cels' layer; null when it draws nothing.</summary>
    private static ActorImage RenderActor(ActorPicture p, AkosData data, int scale, byte[] screen, byte[] shadowFactors, byte[] shadowGains, bool hiRes)
    {
        // The picture and its shade drawn in pooled buffers, copied out (only what they cover) and given back: each frame
        // rendered made its picture and two layers its size, megabytes a second as a room's actors animated.
        byte[] rented = null;
        var shadow = shadowFactors != null ? new AkosShadow(p.ShadowMode, shadowFactors, shadowGains) { Pooled = true } : null;
        try
        {
            if (CostumeFrame(data, p.Costume.Block, p.Frame, scale, p.Mirrored, screen, screen == null ? null : p.Remap, shadow, hiRes, default, Rent) is not var (rgba, ox, oy))
                return null;
            var plan = hiRes ? HiResPlanFor(data, p.Frame, scale, p.Mirrored, p.Remap, shadow?.Mode == 3) : null;
            var hiResActor = plan == null ? null : HiResActor.Build(plan, rgba.Width, rgba.Height, ox, oy, p.Scale);
            // A frame its hi-res cels cover whole leaves its picture empty (every frame of room 14's actors): none made then,
            // the hi-res layer's size the frame's.
            bool empty = hiResActor != null && rgba.Data.AsSpan(0, rgba.Width * rgba.Height * 4).IndexOfAnyExcept((byte)0) < 0;
            (int X, int Y, int Width, int Height) shadowArea = default, lightArea = default;
            var layer = shadow?.Cropped(false, out shadowArea);
            var light = shadow?.Cropped(true, out lightArea);
            return new ActorImage(empty ? null : SkiaImages.Copy(rgba), layer == null ? null : SkiaImages.Copy(layer), ox, oy,
                light == null ? null : SkiaImages.Copy(light), hiResActor)
            {
                ShadowArea = layer == null ? default : SKRectI.Create(shadowArea.X, shadowArea.Y, shadowArea.Width, shadowArea.Height),
                LightArea = light == null ? default : SKRectI.Create(lightArea.X, lightArea.Y, lightArea.Width, lightArea.Height),
                ShadowTables = layer == null ? 0 : shadow.Tables,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MMUCS.Core.Diagnostics.Log.Warn($"Game actor {p.Actor} costume {p.Costume.Number}: {ex.Message}");
            return null;
        }
        finally
        {
            if (rented != null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            shadow?.Release();
        }

        byte[] Rent(int bytes)
        {
            rented = System.Buffers.ArrayPool<byte>.Shared.Rent(bytes);
            Array.Clear(rented, 0, bytes);
            return rented;
        }
    }

    private static AkosFrames.HiResFrame HiResPlanFor(AkosData data, AkosFrame frame, int scale, bool mirrored, int[] remap, bool shadowLayer)
    {
        if (data.ModCels == null || frame is not { IsEmpty: false }) return null;
        lock (data) return AkosFrames.HiResPlan(data, frame, scale, mirrored, remap, shadowLayer);
    }

    /// <summary>Whether every hi-res cel of <paramref name="plan"/> is loaded, asking for those that aren't (all at once, so they load together).</summary>
    private static bool CelsLoaded(AkosFrames.HiResFrame plan, int actorScale)
    {
        bool loaded = true;
        foreach (var step in plan.Steps)
            if (step.Cel != null) loaded &= HiResImages.TryCel(step.Cel, HiResImages.LevelFor(step.Cel, actorScale), out _);
        return loaded;
    }

    /// <summary>
    /// A rendered actor frame: its picture, its shadow and light layers (or null), where the actor's origin is in them, and its
    /// hi-res mod cels' layer (or null).
    /// </summary>
    public sealed record ActorImage(SKImage Image, SKImage Shadow, int OriginX, int OriginY, SKImage Light = null, HiResActor HiRes = null)
    {
        /// <summary>The frame's size: its picture's, or its hi-res layer's when its cels cover it whole and it has no picture.</summary>
        public int Width => Image?.Width ?? HiRes?.Indices.Width ?? 0;

        public int Height => Image?.Height ?? HiRes?.Indices.Height ?? 0;

        /// <summary>Where <see cref="Shadow"/> goes in the frame (it's cut to what it shades); empty: over the whole frame.</summary>
        public SKRectI ShadowArea { get; init; }

        /// <summary>Where <see cref="Light"/> goes in the frame, as <see cref="ShadowArea"/>.</summary>
        public SKRectI LightArea { get; init; }

        /// <summary>The shadow tables <see cref="Shadow"/> shades with (<see cref="AkosShadow.Tables"/>).</summary>
        public int ShadowTables { get; init; }

        /// <summary>
        /// Whether every picture it draws is on the GPU (<see cref="GpuUploads.IsUp"/>, asking for those that aren't; always
        /// true while no host uploads).
        /// </summary>
        public bool Up()
        {
            bool up = GpuUploads.IsUp(Image) & GpuUploads.IsUp(Shadow) & GpuUploads.IsUp(Light);
            if (HiRes != null)
                foreach (var picture in HiRes.Pictures()) up &= GpuUploads.IsUp(picture);
            return up;
        }
    }

    /// <summary>
    /// The actor's last frame, to stand in while this one renders or goes up; none when its scale jumped (<see cref="MaxScaleSlide"/>),
    /// as the last frame at its old size would show for a frame where the actor is now: room 15's stairs on a first visit, Guybrush
    /// full size over the lower level (box 7 at 255, hidden by z-plane 4, then box 6 at 30 in front). That one's rendered at once.
    /// </summary>
    /// <summary>
    /// The frame the actor was last shown in, to stand in while this one renders: none for an actor just shown (not drawn
    /// last frame), whose last frame is from before it was taken away, maybe in another room (the lava bubbles, actors
    /// 24–30 in costume 292, splash big in room 57 and small in room 56: walking from one to the other, room 57's splashes
    /// stood in for room 56's), nor for one whose scale jumped.
    /// </summary>
    private static ActorImage StandIn(ActorFrames frames, ActorPicture p) =>
        p.JustShown || p.FromScale > 0 && Math.Abs(p.Scale - p.FromScale) > MaxScaleSlide ? null : frames?.StandIn(p.Actor, p.Costume.Number);

    /// <summary>The most an actor moves in a frame and still slides there; further is a jump, drawn where it lands.</summary>
    public const int MaxSlide = 32;

    /// <summary>
    /// The most an actor's scale (of 255) changes in a frame and still slides; more is a jump, drawn where it lands at its
    /// size. Walking changes it a few a frame; a box with a scale of its own can change it at once (room 15's stairs: box 7,
    /// at 255 and behind z-plane 4, then box 6 at 30 and in front, which slid drew full size over the lower level).
    /// </summary>
    public const int MaxScaleSlide = 32;

    /// <summary>Whether the actor jumped since the last frame (moved or changed size too much to slide), so is drawn where it lands.</summary>
    public static bool Jumped(ActorPicture p) =>
        Math.Abs(p.X - p.FromX) > MaxSlide || Math.Abs(p.Y - p.FromY) > MaxSlide
        || (p.FromScale > 0 && Math.Abs(p.Scale - p.FromScale) > MaxScaleSlide);

    /// <summary>
    /// Where to draw an actor <paramref name="slide"/> of the way (0–1) from the last frame's place to this
    /// one's; a jump (<see cref="Jumped"/>) isn't slid.
    /// </summary>
    public static (float X, float Y) Slid(ActorPicture p, double slide)
    {
        int dx = p.X - p.FromX, dy = p.Y - p.FromY;
        if (slide >= 1 || Jumped(p)) return (p.X, p.Y);
        double t = Math.Max(0, slide);
        return ((float)(p.FromX + dx * t), (float)(p.FromY + dy * t));
    }

    /// How a costume's full-size picture (at <paramref name="renderScale"/>) maps onto the engine's at <paramref name="scale"/>, across and
    /// down: an engine pixel from the actor's origin is A·u + B for a full-size one u. Fitted to a frame of the costume met at that scale
    /// (its picture's edges where the engine draws them) and kept for the costume's other frames, so the parts that stay put in an
    /// animation stay put on the screen: a fit to each frame's own edges moves the whole picture whenever a part sticks out further
    /// (the boat in room 10 rocking). A fit is only as good as its frame is big (the engine's edges are whole pixels), so one is
    /// fitted again to a frame at least twice the area of the one it came from: a lava bubble's splash (costume 292) starts as a
    /// speck of a pixel or two, and fitted to that its frames after were drawn at full size and hundreds of pixels from the actor
    /// (room 56's splashes on the floor). Null for a frame the engine draws nothing of, and while there's no fit for one too small
    /// to fit to (under <see cref="MinFitPixels"/> across or down, or giving a scale far from the engine's): drawn scaled about
    /// its origin.
    /// </summary>
    private static (float Ax, float Bx, float Ay, float By)? EngineFit(AkosData data, AkosFrame frame, int scale, int renderScale, bool mirror,
        (int L, int T, int R, int B) full)
    {
        var fits = Fits.GetOrCreateValue(data);
        lock (fits)
        {
            int area = (full.R - full.L) * (full.B - full.T);
            bool kept = fits.TryGetValue((scale, renderScale, mirror), out var fit);
            if (kept && area < 2 * fit.Area) return (fit.Ax, fit.Bx, fit.Ay, fit.By);
            if (full.R - full.L < MinFitPixels || full.B - full.T < MinFitPixels ||
                AkosFrames.DrawnBounds(data, frame, scale, mirror) is not var (l, t, r, b))
                return kept ? (fit.Ax, fit.Bx, fit.Ay, fit.By) : null;
            float ax = (float)(r - l) / (full.R - full.L), ay = (float)(b - t) / (full.B - full.T);
            // The engine's picture is its scale table's rows and columns of the full one: near scale / renderScale, give or
            // take a pixel at each edge.
            float expected = (float)AkosFrames.DrawnScale(data, scale) / AkosFrames.DrawnScale(data, renderScale);
            if (Math.Abs(ax - expected) > expected / 4 || Math.Abs(ay - expected) > expected / 4)
                return kept ? (fit.Ax, fit.Bx, fit.Ay, fit.By) : null;
            fits[(scale, renderScale, mirror)] = (ax, l - ax * full.L, ay, t - ay * full.T, area);
            return (ax, l - ax * full.L, ay, t - ay * full.T);
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AkosData, Dictionary<(int, int, bool), (float Ax, float Bx, float Ay, float By, int Area)>> Fits = [];

    /// <summary>The fewest full-size pixels across and down a frame <see cref="EngineFit"/> fits to.</summary>
    private const int MinFitPixels = 16;

    /// <summary>
    /// How much bigger than its picture (rendered at this frame's scale) to draw an actor <paramref name="slide"/> of the
    /// way from the last frame's scale: 1 when it hasn't changed, isn't sliding, or jumped (as <see cref="Slid"/>).
    /// </summary>
    public static float SlidScale(ActorPicture p, double slide)
    {
        if (slide >= 1 || p.FromScale <= 0 || p.FromScale == p.Scale || p.Scale <= 0) return 1;
        if (Jumped(p)) return 1;
        double t = Math.Max(0, slide);
        return (float)((p.FromScale + (p.Scale - p.FromScale) * t) / p.Scale);
    }

    /// <summary>The room's actors as its scripts place them (<see cref="RoomActors.Analyze"/>), drawn as the engine draws them.</summary>
    public static List<SceneActor> Actors(IEnumerable<RoomActor> actors, CancellationToken token = default)
    {
        var list = new List<SceneActor>();
        foreach (var actor in actors)
            if (ActorFrame(actor, token) is { } f)
                list.Add(new SceneActor(SkiaImages.Of(f.Image), f.X, f.Y, 1, actor.ZPlane, actor.SortY, actor.Actor));
        return list;
    }
}
