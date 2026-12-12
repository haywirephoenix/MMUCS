using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using MMUCS.Runtime;
using MMUCS.Runtime.Scripts;
using SkiaSharp;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// The game run by its scripts, drawn headless as the game window draws it: the room the scripts entered,
/// with the objects they show, the cursor image they chose on the pointer, and a click on the page reaching
/// them. Needs the game (MMUCS_GAME); MMUCS_FRAMES=folder saves the frames as PNGs.
/// </summary>
public class ScriptedViewTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    [Fact]
    public void Canvas_positions_reach_the_scripts_on_the_page()
    {
        using var game = new ScriptedGame();
        game.Load(TinyGame());
        game.MoveCursor(GameState.PageToGame(new GamePoint(320, 224)));
        Assert.Equal((320, 224), game.Loop.Mouse);
        Assert.True(game.IsCursorOnPage);
        game.MoveCursor(new GamePoint(10, 10)); // the canvas's left side, off the page
        Assert.False(game.IsCursorOnPage);
    }

    [Fact]
    public async Task The_difficulty_room_shows_with_the_game_s_cursor_and_a_click_moves_on()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        using var game = new ScriptedGame();
        game.Load(root);
        var view = new ScriptedView(game);
        game.Play();
        view.Capture();
        await view.Building;
        Assert.Null(view.Capture().Room.Background); // booted into room 87 between frames: black until a frame runs in it
        while (game.Loop.Frames == 0) game.Tick();

        game.SetMouseCaptured(true);
        game.MoveCursor(GameState.PageToGame(new GamePoint(320, 224)));
        view.Capture();
        await view.CursorLoading;
        var frame = view.Capture();
        Assert.Equal(87, game.CurrentRoom);
        Assert.NotNull(frame.Room);
        var cursor = Assert.NotNull(frame.Cursor);
        Assert.Equal((105, 1), (game.Vm.CursorImage.Object, game.Vm.CursorImage.Image));
        using (var picture = Draw(frame, "scripted-easyhard"))
        {
            Assert.Equal(SKColors.Black, picture.GetPixel(50, 240)); // beside the 640 room
            Assert.NotEqual(SKColors.Black, picture.GetPixel(426, 60));
        }

        // Over the button the cursor loop (local 2007) switches to the cursor's second image a frame later.
        for (int i = 0; i < 30; i++) game.Tick();
        view.Capture();
        await view.CursorLoading;
        Assert.Equal(2, game.Vm.CursorImage.Image);
        Assert.NotNull(view.Capture().Cursor);

        game.Press(MouseButton.Left);
        for (int i = 0; i < 6; i++) game.Tick();
        game.Release(MouseButton.Left);
        for (int i = 0; i < 60 * 5 && game.CurrentRoom == 87; i++) game.Tick();
        Assert.Equal(2, game.CurrentRoom);
        // Before room 2's scene is built the frame is black, not the window's grey stage.
        using (var waiting = Draw(view.Capture(), "scripted-room-change"))
            Assert.Equal(SKColors.Black, waiting.GetPixel(426, 240));
        await view.Building;
        using var thx = Draw(view.Capture(), "scripted-thx");
        Assert.Equal(0, game.Faults);
    }

    [Fact]
    public async Task The_cursor_is_a_hi_res_mod_s_picture_of_its_image_where_the_mod_has_one()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-cursor-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The game as if beside dir/_mods, which has a ×2 mod.
            Directory.CreateDirectory(Path.Combine(dir, "_mods", "Upscaled"));
            File.WriteAllText(Path.Combine(dir, "_mods", "Upscaled", "mod.json"), """{ "enabled": true, "scale": 2 }""");
            using var game = new ScriptedGame();
            game.Load(root, Path.Combine(dir, "COMI.LA0"));
            game.Play();
            game.SetMouseCaptured(true);
            game.MoveCursor(GameState.PageToGame(new GamePoint(320, 224)));
            for (int i = 0; i < 10; i++) game.Tick();
            var (obj, roomNo, image) = game.Vm.CursorImage;
            Assert.True(obj > 0);

            // The cursor's image without the picture: the game's.
            var plainView = new ScriptedView(game);
            plainView.Capture();
            await plainView.CursorLoading;
            var plain = Assert.NotNull(plainView.Capture().Cursor);
            Assert.False(plain.Smooth);

            // With the mod's picture of that image (named as the export names it), at twice its size.
            Assert.True(MMUCS.Core.Scumm.RoomModel.TryCreate(game.Scripts.RoomBlock(roomNo), out var model));
            string name = RoomScripts.ObjectName(root, obj);
            var ro = model.Objects.Single(o => o.Name == name);
            string file = Path.Combine(dir, "_mods", "Upscaled", "rooms", ScummExporters.RoomFolderName(model), "objects", ScummExporters.ObjectFrameFile(ro, image - 1));
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            int w = (int)plain.Bounds.Width * 2, h = (int)plain.Bounds.Height * 2;
            var rgba = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++) (rgba[i * 4], rgba[i * 4 + 2], rgba[i * 4 + 3]) = (255, 255, 255); // magenta
            using (var f = File.Create(file)) MMUCS.Core.Imaging.PngWriter.Write(f, w, h, rgba);

            var view = new ScriptedView(game);
            view.Capture();
            await view.CursorLoading;
            var cursor = Assert.NotNull(view.Capture().Cursor);
            Assert.True(cursor.Smooth);
            Assert.Equal((w, h), (cursor.Image.Width, cursor.Image.Height));
            Assert.Equal(plain.Bounds, cursor.Bounds); // over the game image's place and size, at its hotspot
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_script_s_video_shows_on_the_page_instead_of_the_room()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        using var game = new ScriptedGame();
        game.Load(root, Game);
        var view = new ScriptedView(game);
        game.Play();
        game.SetMouseCaptured(true);
        game.MoveCursor(GameState.PageToGame(new GamePoint(320, 224)));
        for (int i = 0; i < 60; i++) game.Tick();
        game.Press(MouseButton.Left);
        for (int i = 0; i < 6; i++) game.Tick();
        game.Release(MouseButton.Left);
        for (int i = 0; i < 60 * 40 && !game.IsVideoPlaying; i++) game.Tick();
        Assert.Equal("opening.san", game.VideoName);

        // Black while it loads, then its frames, decoded in the background, ten seconds in.
        var loading = view.Capture();
        Assert.Null(loading.Cutscene);
        Assert.Null(loading.Cursor);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (game.Video == null && DateTime.UtcNow < deadline)
        {
            game.Tick();
            await Task.Delay(10);
        }
        for (int i = 0; i < 600; i++) game.Tick();
        view.Capture();
        await view.Decoding;
        var frame = view.Capture();
        var cutscene = Assert.IsType<CutsceneFrame>(frame.Cutscene);
        Assert.Equal((640, 480), (cutscene.Width, cutscene.Height));
        using (var picture = Draw(frame, "scripted-opening-10s"))
        {
            Assert.Equal(SKColors.Black, picture.GetPixel(50, 240)); // the 16:9 sides
            Assert.Contains(Enumerable.Range(0, 48), y => picture.GetPixel(426, y * 10) != SKColors.Black); // the video on the page
        }
        frame.Release();
        loading.Release();

        // Skipped: the room again.
        game.SkipVideo();
        for (int i = 0; i < 30 && game.CurrentRoom == 1; i++) game.Tick();
        var after = view.Capture();
        Assert.Null(after.Cutscene);
        Assert.Equal(4, game.CurrentRoom);
    }

    [Fact]
    public async Task The_first_scene_shows_the_actors_the_scripts_put_there()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        using var game = new ScriptedGame();
        game.Load(root); // no videos: the opening is passed over
        var view = new ScriptedView(game);
        game.Play();
        game.SetMouseCaptured(true);
        game.MoveCursor(GameState.PageToGame(new GamePoint(320, 224)));
        for (int i = 0; i < 60; i++) game.Tick();
        game.Press(MouseButton.Left);
        for (int i = 0; i < 6; i++) game.Tick();
        game.Release(MouseButton.Left);
        for (int i = 0; i < 60 * 60 && game.CurrentRoom != 9; i++) game.Tick();
        for (int i = 0; i < 60 * 5; i++) game.Tick();
        Assert.Equal(9, game.CurrentRoom);
        view.Capture();
        await view.Building;

        var frame = view.Capture();
        var room = Assert.IsType<RoomScene>(frame.Room);
        Assert.Equal(game.Vm.Actors.Pictures.Count, room.Actors.Count);
        var ego = Assert.Single(room.Actors, a => a.Actor == 1);
        // His frame is in palette indices, drawn through the screen's colours (the scene's palette).
        Assert.NotNull(room.Palette);
        using (var pixels = new SKBitmap(ego.Image.Width, ego.Image.Height))
        {
            using (var canvas = new SKCanvas(pixels))
                RoomScene.DrawActor(canvas, ego with { X = 0, Y = 0, Shadow = null }, null, new SKSamplingOptions(SKFilterMode.Nearest), palette: room.Palette);
            Assert.Contains(pixels.Pixels, p => p.Alpha > 0); // Guybrush's costume drew something
            // In the colours on the screen, as the engine draws him: room 9's, lit by its lamp (local 2014), not his own RGBS.
            var screen = Assert.IsType<byte[]>(view.ScreenColours);
            Assert.Equal(screen, game.Vm.Palette.Current);
            var colours = Enumerable.Range(0, 256).Select(i => new SKColor(screen[i * 3], screen[i * 3 + 1], screen[i * 3 + 2])).ToHashSet();
            Assert.All(pixels.Pixels.Where(p => p.Alpha == 255), p => Assert.Contains(p, colours));
        }
        var room9 = game.Vm.RoomPalettes(9)[0];
        Assert.NotEqual(room9[240 * 3 + 2], game.Vm.Palette.Current[240 * 3 + 2]); // the lamp's slots aren't the room's own
        using var picture = Draw(frame, "scripted-cannon");
        Assert.Equal(0, game.Faults);
    }

    [Fact]
    public async Task Smooth_scaling_draws_actors_from_full_size_at_the_engine_s_size_and_held_frames_stay()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        using var game = new ScriptedGame { BootParam = 9 };
        game.Load(root, Game);
        var view = new ScriptedView(game) { FullSizeActors = false };
        game.Play();
        for (int i = 0; i < 60 * 3; i++) game.Tick();
        var engine = Assert.Single(Assert.IsType<RoomScene>((await Settled(view)).Room).Actors, a => a.Actor == 1);

        // Smooth scaling (the default): rendered at 100% and drawn at his scale, the same size and place as the engine's scaled picture, to a pixel or two.
        view.FullSizeActors = true;
        var full = Assert.Single(Assert.IsType<RoomScene>((await Settled(view)).Room).Actors, a => a.Actor == 1);
        int scale = Assert.Single(game.Vm.Actors.Pictures, p => p.Actor == 1).Scale;
        // Sizes are the frame's (its hi-res layer's when its hi-res cels cover it whole and it has no picture of its own).
        if (scale < 255) Assert.True(full.Width > engine.Width);
        Assert.Equal(engine.Width * engine.Scale, full.Width * full.Scale, 2.5);
        Assert.Equal(engine.Height * engine.Scale, full.Height * full.Scale, 2.5);
        Assert.Equal(engine.Y + engine.Height * engine.Scale, full.Y + full.Height * full.Scale, 2.5);
        view.FullSizeActors = false;

        // Held: his picture stays the frame he had while the game runs on.
        view.HoldActorFrames = true;
        var held = Assert.Single(Assert.IsType<RoomScene>((await Settled(view)).Room).Actors, a => a.Actor == 1);
        Assert.True(held.Image != null || held.HiRes != null);
        for (int i = 0; i < 60 * 2; i++)
        {
            game.Tick();
            var now = Assert.Single(Assert.IsType<RoomScene>(view.Capture().Room).Actors, a => a.Actor == 1);
            Assert.Same(held.Image, now.Image);
            Assert.Same(held.HiRes, now.HiRes);
        }
        Assert.Equal(0, game.Faults);
    }

    [Fact]
    public async Task A_talk_line_shows_on_the_page_in_the_game_font()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        using var game = new ScriptedGame();
        game.Load(root, Game);
        var view = new ScriptedView(game) { Text = MMUCS.Player.Text.SubtitleRenderer.Create(game.Fonts, MMUCS.Player.Text.SubtitleFontKind.Game, null, true) };
        game.Play();
        game.SetMouseCaptured(true);
        game.MoveCursor(GameState.PageToGame(new GamePoint(320, 224)));
        for (int i = 0; i < 60; i++) game.Tick();
        game.Press(MouseButton.Left);
        for (int i = 0; i < 6; i++) game.Tick();
        game.Release(MouseButton.Left);
        for (int i = 0; i < 60 * 120 && (game.IsVideoPlaying || game.CurrentRoom != 9 || game.Vm.Subtitles.Count == 0); i++)
        {
            if (game.IsVideoPlaying) game.SkipVideo();
            game.Tick();
        }
        Assert.Single(game.Vm.Subtitles);
        for (int i = 0; i < 12; i++) game.Tick(); // a frame after it went up, so it's in what the frame drew
        var frame = await Settled(view);
        var text = Assert.Single(frame.RoomTexts, t => t is { IsEmpty: false }); // over the talking actor, so it moves with the room
        Assert.Equal(frame.RoomTexts.Count, frame.RoomTextShifts.Count);
        Assert.DoesNotContain(frame.Texts, t => t is { IsEmpty: false });
        // While the line's up its shift holds, however the cameras move (taken each frame, the smooth camera shook it).
        var line = Assert.Single(game.Vm.Subtitles);
        game.SmoothCamera = true;
        for (int i = 0; i < 6 && game.Vm.Subtitles.Contains(line); i++)
        {
            game.Tick();
            game.Present(0.5);
            var later = view.Capture();
            if (later.RoomTexts.Count == 1 && game.Vm.Subtitles.Contains(line)) Assert.Equal(frame.RoomTextShifts[0], later.RoomTextShifts[0]);
        }
        Assert.NotNull(frame.Room);
        using var picture = Draw(frame, "scripted-cannon-talk");
        Assert.Equal(0, game.Faults);
    }

    [Fact]
    public async Task The_inventory_and_verb_coin_show_over_the_room()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        using var game = new ScriptedGame();
        game.Load(root, Game);
        var view = new ScriptedView(game);
        game.Play();
        game.SetMouseCaptured(true);
        game.MoveCursor(GameState.PageToGame(new GamePoint(320, 224)));
        for (int i = 0; i < 60; i++) game.Tick();
        game.Press(MouseButton.Left);
        for (int i = 0; i < 6; i++) game.Tick();
        game.Release(MouseButton.Left);
        for (int i = 0; i < 60 * 200 && game.Loop.Jiffies < 60 * 140; i++)
        {
            if (game.IsVideoPlaying) game.SkipVideo();
            game.Tick();
        }
        Assert.Equal(9, game.CurrentRoom);

        // The inventory: its blasted images load in the background, then the frame has them on the page.
        // The gold tooth (398, icon 163), the lice (472, icon 126) and the insurance money (1107, icon 201)
        // animate through their states 3–6.
        int[] animated = [163, 126, 201];
        foreach (int item in (int[])[398, 472, 1107]) game.Vm.PickUp(item);
        game.MoveCursor(GameState.PageToGame(new GamePoint(320, 300)));
        game.Press(MouseButton.Right);
        for (int i = 0; i < 6; i++) game.Tick();
        game.Release(MouseButton.Right);
        for (int i = 0; i < 30; i++) game.Tick();
        // While they load, the last frame is held: never the icons without the background, or some of them.
        var frame = view.Capture();
        for (int i = 0; i < 100 && frame.Blasts.Count < game.Vm.BlastObjects.Count; i++)
        {
            Assert.Empty(frame.Blasts);
            await view.CursorLoading;
            await view.Building;
            await Task.Delay(20);
            frame = view.Capture();
        }
        Assert.Equal(game.Vm.BlastObjects.Count, frame.Blasts.Count);
        Assert.True(frame.Blasts.Count >= 2);
        Assert.Equal(GameState.PageOrigin.X, frame.Blasts[0].Bounds.X, 3); // inventory-bg-object at the page's 0,0
        using (Draw(frame, "scripted-inventory")) { }

        // Their next frames were loaded with the first: none is missing while they go round their states. They go
        // round together, each through all four, as one would alone (the scripts step their one counter for each).
        var states = animated.ToDictionary(o => o, _ => new HashSet<int>());
        for (int i = 0; i < 60; i++) // 12 frames, a frame every 5 jiffies
        {
            game.Tick();
            frame = view.Capture();
            Assert.Equal(game.Vm.BlastObjects.Count, frame.Blasts.Count);
            var icons = game.Vm.BlastObjects.Where(b => animated.Contains(b.Object)).ToList();
            Assert.Equal(animated.Length, icons.Count);
            Assert.Single(icons.Select(b => b.Image).Distinct());
            foreach (var b in icons) states[b.Object].Add(b.Image);
        }
        foreach (int o in animated) Assert.Equal([3, 4, 5, 6], states[o].Order());

        // The verb coin: actor 50, drawn over the blasts.
        game.Press(MouseButton.Right);
        for (int i = 0; i < 6; i++) game.Tick();
        game.Release(MouseButton.Right);
        for (int i = 0; i < 30; i++) game.Tick();
        game.MoveCursor(GameState.PageToGame(new GamePoint(152, 268)));
        game.Press(MouseButton.Left);
        for (int i = 0; i < 40; i++) game.Tick();
        frame = view.Capture();
        var upper = Assert.IsType<MMUCS.Player.Rooms.RoomScene>(frame.UpperActors);
        Assert.Equal(50, Assert.Single(upper.Actors).Actor);
        using (Draw(frame, "scripted-verb-coin")) { }
        game.Release(MouseButton.Left);
        Assert.Equal(0, game.Faults);
    }

    /// <summary>A root with nothing in it: enough for the input mapping, which needs no game data.</summary>
    private static ScummBlock TinyGame() => new() { Tag = 0, TagName = "empty" };

    /// <summary>
    /// The frame once the room's scene and its actors' hi-res cels are in: a room just entered is black until they are, and
    /// they load on workers (the game doesn't tick meanwhile).
    /// </summary>
    private static async Task<GameFrame> Settled(ScriptedView view)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var frame = view.Capture();
            await view.Building;
            await view.CursorLoading;
            if (!view.IsWaiting) return frame;
            if (started.Elapsed.TotalSeconds > 20) Assert.Fail($"Room {view.Game.CurrentRoom}'s images were still loading after 20 s");
            await Task.Delay(10);
        }
    }

    private static SKBitmap Draw(GameFrame frame, string name)
    {
        var bitmap = new SKBitmap(853, 480);
        using (var canvas = new SKCanvas(bitmap)) frame.Render(canvas, new SKRect(0, 0, 853, 480));
        if (Environment.GetEnvironmentVariable("MMUCS_FRAMES") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(dir, $"{name}.png"), data.ToArray());
        }
        return bitmap;
    }
}
