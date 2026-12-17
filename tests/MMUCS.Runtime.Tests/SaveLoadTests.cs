using MMUCS.Core.Scumm;
using MMUCS.Runtime.Scripts;
using Xunit;

namespace MMUCS.Runtime.Tests;

/// <summary>
/// The scripts' temporary save (ScummVM <c>room save-game</c> / <c>room load-game</c>, handled by
/// <c>scummLoop_handleSaveLoad</c>): the frame loop saves the whole engine and puts it back in place, with
/// <c>game-loaded</c> telling the script that saved it which way it came back; quitting stops the game. The
/// game test (MMUCS_GAME) goes through COMI's F1 menu: Return to Game and Quit.
/// </summary>
public class SaveLoadTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    [Fact]
    public void A_load_in_a_room_leaves_that_room_s_objects_as_the_game_has_them_for_the_next_visit()
    {
        // F1 ▸ Load Game: a save of room 74 loaded while room 92 (the F1 menu) is current, then F1 again.
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var store = new ScriptStore(root);
        var vm = new ScriptVm(store, new VmState(GameLimits.Read(root) ?? GameLimits.Comi));
        var menu = store.Places(92).Select(p => (p.Id, p.X, p.Y, p.Hotspots.ToArray())).ToList();
        vm.StartScene(74);
        var saved = vm.SaveState();
        vm.StartScene(92);
        vm.LoadState(saved);
        Assert.Equal(74, vm.CurrentRoom);
        vm.StartScene(92);
        Assert.Equal(menu.Select(m => (m.Id, m.X, m.Y)), vm.RoomObjects.Select(p => (p.Id, p.X, p.Y)));
        Assert.Equal(menu.Select(m => m.Item4), store.Places(92).Select(p => p.Hotspots.ToArray()));
        Assert.Contains(vm.RoomObjects, p => p.Id == 1399); // the menu's 3D checkbox, which its scripts place text by
    }

    [Fact]
    public void A_temporary_save_puts_everything_back_in_the_live_objects_and_the_saving_script_sees_game_loaded()
    {
        // Global 10 saves, then writes game-loaded to var100 when it carries on; global 11 loads.
        var save = new Asm().Sub(0xab, 0x5D).Break().PushVar(EngineVars.GameLoaded).Write(100).Push(7).Write(101).End().Global(10);
        var load = new Asm().Push(0).Sub(0xab, 0x5E).Break().End().Global(11);
        var store = ScriptStore.Of([save, load], [], new Dictionary<int, (int, int)> { [5] = (640, 480) });
        var vm = new ScriptVm(store, new VmState(GameLimits.Comi));
        vm.Faulted += f => throw new Xunit.Sdk.XunitException(f.ToString());
        vm.State[EngineVars.TimerNext] = 1;
        vm.StartScene(5);
        var loop = new FrameLoop(vm);
        int saved = 0, loaded = 0;
        loop.StateSaved += () => saved++;
        loop.StateLoaded += () => loaded++;
        var actor = vm.Actors[3];
        actor.X = 100;
        vm.RunScript(10);

        loop.RunFrame(1); // saved at the frame's start, then global 10 carries on into the game as it was
        Assert.Equal((1, 0, 0, 7), (saved, loaded, vm.State[100], vm.State[101]));
        Assert.NotNull(vm.TemporaryState);

        vm.State[101] = 0;
        vm.State[102] = 9;
        actor.X = 300;
        vm.RunScript(11);
        loop.RunFrame(1); // loaded: global 10 is back where it saved, and finds game-loaded set
        Assert.Equal(1, loaded);
        Assert.Equal((1, 7, 0), (vm.State[100], vm.State[101], vm.State[102]));
        Assert.Same(actor, vm.Actors[3]); // the live objects were restored, not replaced
        Assert.Equal(100, actor.X);
        Assert.DoesNotContain(vm.State.Slots, s => s.IsAlive);

        // The save is left as it was: loading it again goes back once more.
        actor.X = 5;
        vm.LoadState(vm.TemporaryState);
        Assert.Equal(100, actor.X);
        Assert.Equal(10, vm.State.Slots.Single(s => s.IsAlive).Number);

        // A save leaves out what isn't state ([NonSerialized]): it doesn't hold the save before it.
        Assert.Null(vm.SaveState().TemporaryState);
    }

    [Fact]
    public void A_load_keeps_the_host_s_settings_the_text_language_and_the_pirate_song_mod()
    {
        // A save made in English, before the pirate-song mod's flag existed (or with the mod off), loaded into a game in
        // Spanish with the mod on: the language and the flag stay, else global 319 would see Spanish without the mod and
        // leave the song out. The window's view width and debug mode are the host's too.
        var store = ScriptStore.Of([], [], new Dictionary<int, (int, int)> { [5] = (640, 480) });
        var old = new ScriptVm(store, new VmState(GameLimits.Comi));
        old.StartScene(5);
        old.State[100] = 42;
        using var file = new MemoryStream();
        StateFile.Write(file, old.SaveState());

        var vm = new ScriptVm(store, new VmState(GameLimits.Comi)) { Language = 5, SongInEveryLanguage = true, ViewWidth = 854, DebugMode = true };
        file.Position = 0;
        vm.LoadState((ScriptVm)StateFile.Read(file, vm));
        Assert.Equal(42, vm.State[100]);
        Assert.Equal((5, true, 854, true), (vm.Language, vm.SongInEveryLanguage, vm.ViewWidth, vm.DebugMode));

        // The temporary save (the F1 menu's) keeps them too.
        vm.LoadState(old.SaveState());
        Assert.Equal((5, true, 854, true), (vm.Language, vm.SongInEveryLanguage, vm.ViewWidth, vm.DebugMode));
    }

    [Fact]
    public void A_load_keeps_the_host_s_music_even_from_a_save_written_without_it()
    {
        // A save written while the engine had no music (loaded from one older than the hook) mustn't take the
        // live music away: the song in room 52 waits on its position (kernel-get 225).
        var store = ScriptStore.Of([], [], new Dictionary<int, (int, int)> { [5] = (640, 480) });
        var old = new ScriptVm(store, new VmState(GameLimits.Comi));
        old.StartScene(5);
        old.State[100] = 42;
        using var file = new MemoryStream();
        StateFile.Write(file, old.SaveState());

        var vm = new ScriptVm(store, new VmState(GameLimits.Comi));
        var music = new Sound.SilentMusic();
        var effects = new Sound.SoundEffects(_ => null);
        vm.Music = music;
        vm.Effects = effects;
        file.Position = 0;
        vm.LoadState((ScriptVm)StateFile.Read(file, vm));
        Assert.Equal(42, vm.State[100]);
        Assert.Same(music, vm.Music);
        Assert.Same(effects, vm.Effects);

        // The temporary save (the F1 menu's) keeps them too.
        vm.LoadState(old.SaveState());
        Assert.Same(music, vm.Music);
    }

    [Fact]
    public void A_load_puts_the_line_s_speech_back_where_it_was_when_the_save_was_taken()
    {
        if (Game == null) return;
        var save = new Asm().Sub(0xab, 0x5D).Break().End().Global(10);
        var load = new Asm().Push(0).Sub(0xab, 0x5E).Break().End().Global(11);
        var vm = new ScriptVm(ScriptStore.Of([save, load], [], new Dictionary<int, (int, int)> { [5] = (640, 480) }), new VmState(GameLimits.Comi));
        vm.Faulted += f => throw new Xunit.Sdk.XunitException(f.ToString());
        vm.State[EngineVars.TimerNext] = 1;
        vm.StartScene(5);
        var loop = new FrameLoop(vm);
        var voice = new Sound.VoicePlayer(Sound.VoicePlayer.FromBundles(Game)); // no mixer: it moves on only by Update
        ScriptedGame.FollowSaves(loop, null, voice, null);

        voice.Start("CNWY034", 2); // Wally: "Blast ye scurvy dogs!"
        voice.Update(30);
        var place = Assert.IsType<Sound.SpeechPlace>(voice.Place);
        Assert.True(place.Frame > 0);
        vm.RunScript(10);
        loop.RunFrame(1); // saved, with the speech half a second in

        voice.Stop(); // the F1 menu's room change cuts it
        vm.RunScript(11);
        loop.RunFrame(1); // loaded: the speech carries on from where it was
        Assert.Equal(place, voice.Place);
    }

    [Fact]
    public void Quit_and_query_quit_ask_the_host_to_quit()
    {
        var quit = new Asm().Sub(0xb3, 0x29).End().Global(10);
        var query = new Asm().List(34).Op(0xba).End().Global(11);
        var vm = new ScriptVm(ScriptStore.Of([quit, query], []), new VmState(GameLimits.Comi));
        vm.Unhandled += c => throw new Xunit.Sdk.XunitException(c.ToString());
        int asked = 0;
        vm.QuitRequested += () => asked++;
        vm.RunScript(10);
        vm.RunScript(11);
        Assert.Equal(2, asked);
    }

    [Fact]
    public void The_F1_menu_returns_to_the_game_as_it_was_and_its_quit_stops_and_clears_the_game()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        using var game = new ScriptedGame { BootParam = 9 };
        game.Load(root, Game);
        game.Play();
        void Seconds(double s) { for (int i = 0; i < s * 60; i++) game.Tick(); }
        void Click(int x, int y)
        {
            game.Loop.Mouse = (x, y);
            game.Loop.Press(Scripts.MouseButton.Left);
            Seconds(0.1);
            game.Loop.Release(Scripts.MouseButton.Left);
        }
        Seconds(3);
        Assert.Equal(9, game.CurrentRoom);
        var running = game.Vm.State.Slots.Where(s => s.IsAlive).Select(s => (s.Number, s.Pc)).ToList();
        int musicState = game.Music?.State.SoundId ?? 0;
        var musicPlace = game.MusicOutput?.Place;

        game.PressKey(FrameLoop.F1Key);
        Seconds(2);
        Assert.Equal(92, game.CurrentRoom);
        Assert.NotNull(game.Vm.TemporaryState);

        Click(472, 252); // Return to Game
        Seconds(0.2);
        Assert.Equal(9, game.CurrentRoom);
        foreach (var (number, _) in running) Assert.Contains(game.Vm.State.Slots, s => s.IsAlive && s.Number == number);
        Assert.DoesNotContain(game.Vm.State.Slots, s => s.IsAlive && s.Number == 448);
        if (game.Music != null) Assert.Equal(musicState, game.Music.State.SoundId);
        // The track that played goes on from where it was when F1 was pressed, not from its start.
        if (game.MusicOutput is { } output) Assert.Equal(musicPlace?.Cue, output.Current);
        Assert.Equal(0, game.Faults);

        // The save page clears its texts as it leaves (kernel-set 24, clearTextQueue): the table of contents
        // comes back without the slot names over it.
        game.PressKey(FrameLoop.F1Key);
        Seconds(2);
        Click(472, 172); // Save Game
        Seconds(1.5);
        Assert.Contains(game.Vm.ScreenTexts, t => t.Text.StartsWith("Choose a slot"));
        game.PressKey(27);
        for (int i = 0; i < 60; i++)
        {
            game.Tick();
            if (game.Vm.ScreenTexts.Any(t => t.Text == "TABLE of CONTENTS"))
                Assert.DoesNotContain(game.Vm.ScreenTexts, t => t.Text.StartsWith("Choose a slot"));
        }
        Assert.Contains(game.Vm.ScreenTexts, t => t.Text == "TABLE of CONTENTS");
        Click(472, 252); // Return to Game
        Seconds(0.2);
        Assert.Equal(9, game.CurrentRoom);

        int quits = 0;
        game.Quit += () => quits++;
        game.PressKey(FrameLoop.F1Key);
        Seconds(2);
        Assert.Equal(92, game.CurrentRoom);
        Click(472, 292); // Quit
        Seconds(0.2);
        Assert.Equal(1, quits);
        Assert.False(game.IsPlaying);
        Assert.Equal(0, game.CurrentRoom);
        Assert.Null(game.Vm.TemporaryState);
        Assert.DoesNotContain(game.Vm.State.Slots, s => s.IsAlive);

        game.Play(); // boots afresh
        Seconds(1);
        Assert.Equal(9, game.CurrentRoom);
    }
}
