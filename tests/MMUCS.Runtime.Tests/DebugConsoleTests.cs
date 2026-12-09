using MMUCS.Core.Scumm;
using MMUCS.Runtime.Scripts;
using Xunit;

namespace MMUCS.Runtime.Tests;

/// <summary>
/// The game window's debug console (F12) reads and changes the engine through ScummVM-named commands: variables by
/// number or name, scripts started and stopped, rooms entered, actors and objects moved and set.
/// </summary>
public class DebugConsoleTests
{
    private static (ScriptVm Vm, DebugConsole Console) Machine(params ScriptCode[] scripts)
    {
        var store = ScriptStore.Of(scripts, [], new Dictionary<int, (int, int)> { [5] = (1280, 480), [6] = (640, 480) });
        var vm = new ScriptVm(store, new VmState(GameLimits.Comi));
        vm.Faulted += f => throw new Xunit.Sdk.XunitException(f.ToString());
        return (vm, new DebugConsole(vm));
    }

    [Fact]
    public void Var_reads_and_sets_globals_by_number_or_name()
    {
        var (vm, console) = Machine();
        Assert.Equal("var100 = 7", console.Execute("var 100 7"));
        Assert.Equal(7, vm.State[100]);
        vm.State[EngineVars.RoomWidth] = 1280;
        Assert.Equal("var1 (room-width) = 1280", console.Execute("var room-width"));
        Assert.Equal("var1 (room-width) = 640", console.Execute("VAR Room-Width 640"));
        Assert.Equal(640, vm.State[EngineVars.RoomWidth]);
        // A part of a name lists the names that have it.
        string listed = console.Execute("var room-");
        Assert.Contains("room-width", listed);
        Assert.Contains("room-height", listed);
        Assert.StartsWith("Usage:", console.Execute("var 100 seven"));
    }

    [Fact]
    public void Bitvar_reads_and_sets_bits()
    {
        var (vm, console) = Machine();
        Assert.Equal("bit12 = 1", console.Execute("bitvar 12 1"));
        Assert.True(vm.State.Bit(12));
        Assert.Equal("bit12 = 0", console.Execute("bitvar 12 0"));
        Assert.False(vm.State.Bit(12));
    }

    [Fact]
    public void Script_run_starts_it_and_kill_stops_it()
    {
        var (vm, console) = Machine(
            new Asm().Push(3).Write(100).End().Global(10),
            new Asm().Label("loop").Break().Jump(0x66, "loop").Global(11)); // jump: forever, a break a frame
        Assert.Equal("Script 10 ran to its end.", console.Execute("script 10 run"));
        Assert.Equal(3, vm.State[100]);

        Assert.Equal("Script 11 started, and is running.", console.Execute("script 11 run"));
        Assert.Contains("Global       11", console.Execute("scripts"));
        Assert.Equal("Script 11 stopped.", console.Execute("script 11 kill"));
        Assert.False(vm.IsScriptRunning(11));
        Assert.Equal("Script 11 isn't running.", console.Execute("script 11 kill"));
        Assert.Equal("No scripts are running.", console.Execute("scripts"));

        Assert.Equal("Error: no global script 99", console.Execute("script 99 run"));
        Assert.StartsWith("Usage:", console.Execute("script 10"));
    }

    [Fact]
    public void Room_enters_the_room_with_the_ego_and_runs_its_entry_code()
    {
        var (vm, console) = Machine(new Asm().Push(1).Write(100).End().Entry(5));
        vm.State[EngineVars.Ego] = 1;
        vm.CurrentRoom = 6;
        // No code goes into room 5, so the ego goes along where it stood, as ScummVM's room command does.
        Assert.Equal("Went to room 5 with the ego where it stood: no code enters it with constants.", console.Execute("room 5"));
        Assert.Equal((5, 1, 5), (vm.CurrentRoom, vm.State[100], vm.Actors[1].Room));
        Assert.StartsWith("Room 5, 0 objects, camera at 320, 240", console.Execute("room"));
        Assert.Equal("There's no room 99.", console.Execute("room 99"));
        Assert.Equal(5, vm.CurrentRoom);
        Assert.StartsWith("Usage:", console.Execute("room 5 sideways"));
    }

    /// <summary>
    /// Rooms 5 and 6, door object 7 in room 5 (its hotspot at 130,240), and code going into them: room 6's object
    /// 20 puts the ego at door 7 and enters room 5, where the ego walks on to 300,250; global 1 puts the ego at
    /// 50,60 in room 5; global 2 enters room 6 alone (a close-up).
    /// </summary>
    private static (ScriptVm Vm, DebugConsole Console) Doors()
    {
        var limits = GameLimits.Comi with { IndexObjects = [.. Enumerable.Range(0, 30).Select(i => ((byte)0, (byte)(i == 7 ? 5 : i == 20 ? 6 : 0), 0u))] };
        var door = new ObjectPlace(1, 7, 0, 0, 100, 200, 50, 80) { ActorDir = 140, Hotspots = [(30, 40)] };
        var store = ScriptStore.Of([
                new Asm().Push(1).Push(50).Push(60).Push(5).Op(0xa1).Push(5).Op(0x9d).End().Global(1),
                new Asm().Push(6).Op(0x9d).End().Global(2)],
            [Asm.Object(20, 6, (9, new Asm().Push(1).Push(7).Op(0xa2).Push(5).Op(0x9d).Push(1).Push(300).Push(250).Op(0xa0).End()))],
            new Dictionary<int, (int, int)> { [5] = (1280, 480), [6] = (640, 480) },
            new Dictionary<int, IReadOnlyList<ObjectPlace>> { [5] = [door] });
        var vm = new ScriptVm(store, new VmState(limits));
        vm.Faulted += f => throw new Xunit.Sdk.XunitException(f.ToString());
        vm.State[EngineVars.Ego] = 1;
        vm.CurrentRoom = 6;
        vm.Actors.Put(vm.Actors[1], 400, 400, 6);
        return (vm, new DebugConsole(vm));
    }

    [Fact]
    public void Room_comes_in_at_a_door_as_the_game_s_code_does()
    {
        var (vm, console) = Doors();
        Assert.Equal("Went to room 5: the ego at door 7, walking to 300, 250, as room 6 object 20 does.", console.Execute("room 5"));
        var ego = vm.Actors[1];
        Assert.Equal((5, 5, true), (vm.CurrentRoom, ego.Room, ego.Visible));
        Assert.Equal((130, 240, 315), (ego.X, ego.Y, ego.Facing)); // at the door, facing away from it
        Assert.Equal((300, 250), (ego.WalkDestX, ego.WalkDestY));
        Assert.Equal(1, vm.CameraFollows);
    }

    [Fact]
    public void Room_lists_the_ways_in_and_picks_one()
    {
        var (vm, console) = Doors();
        Assert.Equal("Ways into room 5 (room 5 k goes in by the k-th):\n"
            + "   1: the ego at door 7, walking to 300, 250, as room 6 object 20 does\n"
            + "   2: the ego at 50, 60, as global 1 does", console.Execute("room 5 doors"));
        Assert.Equal(6, vm.CurrentRoom); // listing goes nowhere
        Assert.Equal("Went to room 5: the ego at 50, 60, as global 1 does.", console.Execute("room 5 2"));
        Assert.Equal((5, 50, 60), (vm.Actors[1].Room, vm.Actors[1].X, vm.Actors[1].Y));
        Assert.Equal("Room 5 has 2 ways in: room 5 doors lists them.", console.Execute("room 5 3"));
    }

    [Fact]
    public void Room_leaves_the_ego_out_of_a_close_up()
    {
        var (vm, console) = Doors();
        console.Execute("room 5");
        Assert.Equal("Went to room 6: without the ego, as global 2 does.", console.Execute("room 6"));
        Assert.Equal((6, 5), (vm.CurrentRoom, vm.Actors[1].Room));
        Assert.False(vm.Actors[1].Visible);
        Assert.Equal(0, vm.CameraFollows);
    }

    [Fact]
    public void Room_scummvm_takes_the_ego_along_where_it_stood()
    {
        var (vm, console) = Doors();
        Assert.Equal("Went to room 5 with the ego where it stood (ScummVM's way).", console.Execute("room 5 scummvm"));
        Assert.Equal((5, 5, 400, 400), (vm.CurrentRoom, vm.Actors[1].Room, vm.Actors[1].X, vm.Actors[1].Y));
    }

    [Fact]
    public void Room_entrances_are_found_in_the_game_s_code()
    {
        if (Game == null) return;
        var root = ScummProject.Load(ScummProject.FindRelatedFiles(Game), null);
        var store = new ScriptStore(root);
        var objects = new VmState(GameLimits.Read(root)).Objects;
        var entrances = RoomEntrances.Find(store, o => objects.IsObject(o) ? objects.Room(o) : 0);
        // Global 145 (from the town) puts Guybrush at clearing-a-town-door and enters room 22, then walks him to 283,301.
        Assert.Contains(entrances.Of(22), e => e is { Kind: EntranceKind.Door, Object: 582, WalkX: 283, WalkY: 301, From.Kind: ScriptKind.Global, From.Number: 145 });
        Assert.True(entrances.Of(22)[0].WithEgo);
        // Global 158 puts him in the chicken shop (16) and has the camera follow him, which starts the room.
        Assert.Contains(entrances.Of(16), e => e is { Kind: EntranceKind.Spot, X: 460, Y: 334, From.Number: 158 });
        // The chapter cards are entered without him.
        Assert.Equal([EntranceKind.NoEgo], entrances.Of(4).Select(e => e.Kind));
        int rooms = store.RoomNumbers.Count(r => entrances.Of(r).Count > 0), withEgo = store.RoomNumbers.Count(r => entrances.Of(r) is [{ WithEgo: true }, ..]);
        Assert.True(withEgo > 50, $"{rooms} rooms entered, {withEgo} with the ego");
    }

    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    [Fact]
    public void Actor_lists_the_room_s_actors_and_moves_them()
    {
        var (vm, console) = Machine();
        vm.CurrentRoom = 5;
        Assert.Equal("No actors in room 5.", console.Execute("actor"));
        vm.Actors.Put(vm.Actors[2], 100, 200, 5);
        Assert.Contains("actor  2:", console.Execute("actor"));
        string moved = console.Execute("actor 2 300 250");
        Assert.Contains("at  300,  250 room   5", moved);
        Assert.Equal((300, 250), (vm.Actors[2].X, vm.Actors[2].Y));
        Assert.StartsWith("Error: there's no actor 0", console.Execute("actor 0"));
    }

    [Fact]
    public void Object_shows_and_sets_its_state_and_owner()
    {
        var (vm, console) = Machine();
        Assert.Contains("state   2", console.Execute("object 200 state 2"));
        Assert.Equal(2, vm.State.Objects.State(200));
        Assert.Contains("owner    4", console.Execute("object 200 owner 4"));
        Assert.Equal(4, vm.State.Objects.Owner(200));
        Assert.StartsWith("Error: state 300 out of range", console.Execute("object 200 state 300"));
        Assert.StartsWith("There's no object 0", console.Execute("object 0"));
    }

    [Fact]
    public void Unknown_commands_help_and_completion()
    {
        var (_, console) = Machine();
        Assert.Equal("", console.Execute("   "));
        Assert.StartsWith("Unknown command 'warp'", console.Execute("warp 5"));
        Assert.Contains("script n run|kill", console.Execute("help"));
        Assert.StartsWith("camera [x y]", console.Execute("help camera"));
        Assert.Equal(["script", "scripts"], console.Complete("scr"));
        Assert.Contains("var room-width", console.Complete("var room-w"));
        Assert.Empty(console.Complete("room 5"));
        // Debug and faults are the game's: a console on an engine alone hasn't them.
        Assert.DoesNotContain("debug", console.Commands);
    }

    [Fact]
    public void A_game_s_console_has_debug_faults_and_pause_and_waits_for_the_game()
    {
        using var game = new ScriptedGame();
        var console = new DebugConsole(game);
        Assert.Contains("pause", console.Commands);
        Assert.Contains("debug", console.Commands);
        Assert.Contains("faults", console.Commands);
        Assert.Equal("No game is loaded yet.", console.Execute("pause"));
        Assert.StartsWith("pause [on|off]", console.Execute("help pause"));
    }
}
