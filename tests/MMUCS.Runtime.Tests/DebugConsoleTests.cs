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
        Assert.Equal("Went to room 5.", console.Execute("room 5"));
        Assert.Equal((5, 1, 5), (vm.CurrentRoom, vm.State[100], vm.Actors[1].Room));
        Assert.StartsWith("Room 5, 0 objects, camera at 320, 240", console.Execute("room"));
        Assert.Equal("There's no room 99.", console.Execute("room 99"));
        Assert.Equal(5, vm.CurrentRoom);
    }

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
