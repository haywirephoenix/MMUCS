using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using MMUCS.Core.Scumm;
using MMUCS.Runtime.Scripts;

namespace MMUCS.Runtime;

/// <summary>
/// The game window's debug console (F12): commands that read and change the running engine, named after
/// ScummVM's debugger's (room, actor, object, scripts, script, var, bitvar, camera, debug). Commands that change
/// the engine run on its thread between frames (<see cref="ScriptedGame.RunDebug"/>), so a script they start
/// runs as a script started by the game would; reading commands also work while a frame is parked in a video.
/// </summary>
public sealed class DebugConsole
{
    private sealed record Command(string Name, string Usage, string Help, Func<string[], bool> Changes, Func<string[], string> Run);

    private readonly Func<ScriptVm> _vm;
    private readonly ScriptedGame _game;
    private readonly Dictionary<string, Command> _commands = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A console on a game window's game.</summary>
    public DebugConsole(ScriptedGame game) : this(() => game.Vm, game) { }

    /// <summary>A console on an engine alone (tests): commands run on the calling thread, and debug and faults aren't there.</summary>
    public DebugConsole(ScriptVm vm) : this(() => vm, null) { }

    private DebugConsole(Func<ScriptVm> vm, ScriptedGame game)
    {
        _vm = vm;
        _game = game;
        Add("help", "help [command]", "Lists the commands, or says what one does.", Never, Help);
        Add("room", "room [n]", "Shows the current room, or goes to room n with the ego (its entry code runs).", a => a.Length > 0, Room);
        Add("actor", "actor [n [x y | costume c | show | hide]]", "Lists the actors in the room, shows actor n, or moves it, dresses it, shows or hides it.", a => a.Length > 1, ActorCommand);
        Add("object", "object [n [state s | owner o | pickup]]", "Lists the room's objects, shows object n, or sets its state or owner, or has the ego pick it up.", a => a.Length > 1, ObjectCommand);
        Add("scripts", "scripts", "Lists the running script slots.", Never, Scripts);
        Add("script", "script n run|kill", "Starts global or local script n, or stops every copy of it.", a => a.Length > 0, Script);
        Add("var", "var n|name [value]", "Shows or sets a global variable; a part of a name lists the names that have it.", a => a.Length > 1, Var);
        Add("bitvar", "bitvar n|name [0|1]", "Shows or sets a bit variable; a part of a name lists the names that have it.", a => a.Length > 1, BitVar);
        Add("camera", "camera [x y]", "Shows the camera, or puts it at x, y.", a => a.Length > 0, Camera);
        if (game != null)
        {
            Add("pause", "pause [on|off]", "Pauses the game or carries it on (the toolbar's Pause and Play); with nothing, switches.", Never, Pause);
            Add("debug", "debug [on|off]", "Shows or switches the verbose trace (rooms, videos, warnings and faults into the log).", Never, Debug);
            Add("faults", "faults", "Says how many script faults there were and the last one.", Never, Faults);
        }
    }

    private static bool Never(string[] args) => false;

    private void Add(string name, string usage, string help, Func<string[], bool> changes, Func<string[], string> run) =>
        _commands[name] = new Command(name, usage, help, changes, run);

    /// <summary>The command names, in the order help lists them.</summary>
    public IEnumerable<string> Commands => _commands.Keys;

    /// <summary>Runs one line and returns what it says back (several lines for a list).</summary>
    public string Execute(string line)
    {
        var words = (line ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return "";
        if (!_commands.TryGetValue(words[0], out var command)) return $"Unknown command '{words[0]}': help lists them.";
        var args = words[1..];
        if (command.Name != "help" && _vm() == null) return "No game is loaded yet.";
        try
        {
            // A change to the engine runs on its thread, between frames.
            return _game != null && command.Changes(args)
                ? _game.RunDebug(() => command.Run(args))
                : command.Run(args);
        }
        catch (UsageException) { return $"Usage: {command.Usage}"; }
        catch (Exception ex) when (ex is ScriptException or InvalidOperationException or ArgumentException)
        {
            return $"Error: {ex.Message}";
        }
    }

    /// <summary>
    /// What Tab completes <paramref name="line"/> to: the command names that start with the first word, or for
    /// var and bitvar the variable names that start with the second; none when nothing fits.
    /// </summary>
    public IReadOnlyList<string> Complete(string line)
    {
        line ??= "";
        int space = line.IndexOf(' ');
        if (space < 0) return [.. _commands.Keys.Where(c => c.StartsWith(line, StringComparison.OrdinalIgnoreCase)).Order()];
        string command = line[..space], rest = line[(space + 1)..].TrimStart();
        if (rest.Contains(' ')) return [];
        var names = command.ToLowerInvariant() switch
        {
            "var" => VariableNames.Globals.Values,
            "bitvar" => VariableNames.Bits.Values,
            _ => null,
        };
        if (names == null) return [];
        return [.. names.Where(n => n.StartsWith(rest, StringComparison.OrdinalIgnoreCase)).Distinct().Order().Select(n => $"{command} {n}")];
    }

    private sealed class UsageException : Exception;

    private static int Number(string word) =>
        int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : throw new UsageException();

    private ScriptVm Vm => _vm();

    private string Help(string[] args)
    {
        if (args.Length > 0)
            return _commands.TryGetValue(args[0], out var c) ? $"{c.Usage}\n  {c.Help}" : $"Unknown command '{args[0]}'.";
        var sb = new StringBuilder("Commands (Tab completes, Up and Down go through the history, F12 or Esc closes):");
        foreach (var c in _commands.Values) sb.Append($"\n  {c.Usage,-44} {c.Help}");
        sb.Append($"\n  {"clear",-44} Empties the console.");
        return sb.ToString();
    }

    private string RoomLine(int room) => Vm.Scripts.RoomName(room) is { } name ? $"{room} ({name})" : room.ToString(CultureInfo.InvariantCulture);

    private string Room(string[] args)
    {
        var vm = Vm;
        if (args.Length == 0) return $"Room {RoomLine(vm.CurrentRoom)}, {vm.RoomObjects.Count} objects, camera at {vm.CameraX}, {vm.CameraY}.";
        if (args.Length != 1) throw new UsageException();
        int room = Number(args[0]);
        if (room <= 0 || vm.Scripts.RoomSize(room) == null) return $"There's no room {room}.";
        // ScummVM's room command: the ego goes along, then the scene starts.
        if (vm.Actors.Find(vm.State[EngineVars.Ego]) is { Number: > 0 } ego) ego.Room = room;
        vm.StartScene(room);
        return $"Went to room {RoomLine(room)}.";
    }

    private static string ActorLine(Actor a) =>
        $"actor {a.Number,2}: costume {a.Costume,4} at {a.X,4}, {a.Y,4} room {a.Room,3} box {(a.Walkbox == Actor.InvalidBox ? "-" : a.Walkbox.ToString(CultureInfo.InvariantCulture)),3} facing {a.Facing,3}"
        + (a.Visible ? "" : " (hidden)") + (a.Moving != 0 ? " (walking)" : "") + (string.IsNullOrEmpty(a.Name) ? "" : $" \"{a.Name}\"");

    private string ActorCommand(string[] args)
    {
        var vm = Vm;
        if (args.Length == 0)
        {
            var here = vm.Actors.All.Where(a => a.Number > 0 && a.Room == vm.CurrentRoom).ToList();
            if (here.Count == 0) return $"No actors in room {vm.CurrentRoom}.";
            int ego = vm.State[EngineVars.Ego];
            return string.Join('\n', here.Select(a => ActorLine(a) + (a.Number == ego ? " (ego)" : "")));
        }
        var actor = vm.Actors.Find(Number(args[0])) is { Number: > 0 } found ? found : throw new ScriptException($"there's no actor {args[0]} (1–{ActorTable.Count - 1})");
        switch (args.Length)
        {
            case 1:
                return ActorLine(actor);
            case 2 when args[1].Equals("show", StringComparison.OrdinalIgnoreCase):
                vm.Actors.Show(actor);
                return ActorLine(actor);
            case 2 when args[1].Equals("hide", StringComparison.OrdinalIgnoreCase):
                vm.Actors.Hide(actor);
                return ActorLine(actor);
            case 3 when args[1].Equals("costume", StringComparison.OrdinalIgnoreCase):
                vm.Actors.SetCostume(actor, Number(args[2]));
                return ActorLine(actor);
            case 3:
                vm.Actors.StopMoving(actor);
                vm.Actors.Put(actor, Number(args[1]), Number(args[2]), vm.CurrentRoom);
                return ActorLine(actor);
            default:
                throw new UsageException();
        }
    }

    private string ObjectName(int obj) => Vm.NameOf(obj) is { Length: > 0 } name ? Encoding.Latin1.GetString(name) : null;

    private string ObjectLine(int obj)
    {
        var objects = Vm.State.Objects;
        int owner = objects.Owner(obj);
        string name = ObjectName(obj);
        return $"object {obj,4}: state {objects.State(obj),3} owner {(owner == ObjectTables.RoomOwner ? "room" : owner.ToString(CultureInfo.InvariantCulture)),4} home room {objects.Room(obj),3} classes 0x{objects.Classes(obj):X8}"
            + (objects.InInventory(obj) ? " (in the inventory)" : "") + (name != null ? $" \"{name}\"" : "");
    }

    private string ObjectCommand(string[] args)
    {
        var vm = Vm;
        var objects = vm.State.Objects;
        if (args.Length == 0)
        {
            var ids = vm.RoomObjects.Select(p => p.Id).Where(objects.IsObject).Distinct().ToList();
            return ids.Count == 0 ? $"No objects in room {vm.CurrentRoom}." : string.Join('\n', ids.Select(ObjectLine));
        }
        int obj = Number(args[0]);
        if (!objects.IsObject(obj)) return $"There's no object {obj} (1–{objects.Count - 1}).";
        switch (args.Length)
        {
            case 1:
                return ObjectLine(obj);
            case 2 when args[1].Equals("pickup", StringComparison.OrdinalIgnoreCase):
                vm.PickUp(obj);
                return ObjectLine(obj);
            case 3 when args[1].Equals("state", StringComparison.OrdinalIgnoreCase):
                objects.SetState(obj, Number(args[2]));
                vm.UpdateObjectStates();
                return ObjectLine(obj);
            case 3 when args[1].Equals("owner", StringComparison.OrdinalIgnoreCase):
                vm.SetOwner(obj, Number(args[2]));
                return ObjectLine(obj);
            default:
                throw new UsageException();
        }
    }

    private string Scripts(string[] args)
    {
        var vm = Vm;
        var alive = vm.State.Slots.Where(s => s.IsAlive).ToList();
        if (alive.Count == 0) return "No scripts are running.";
        return string.Join('\n', alive.Select(s =>
            $"slot {s.Index,2}: {s.Kind,-9} {s.Number,5} {s.Status,-8} pc {s.Pc,5}" + (s.Kind == ScriptKind.Object ? $" verb {s.Verb}" : "")
            + (s.Delay > 0 ? $" delay {s.Delay}" : "") + (s.Frozen ? $" frozen ×{s.FreezeCount}" : "") + (s.CutsceneOverride != 0 ? " (override)" : "")
            + (vm.State.Current == s ? " (current)" : "")));
    }

    private string Script(string[] args)
    {
        if (args.Length != 2) throw new UsageException();
        int number = Number(args[0]);
        var vm = Vm;
        switch (args[1].ToLowerInvariant())
        {
            case "run":
                vm.RunScript(number);
                return vm.IsScriptRunning(number) ? $"Script {number} started, and is running." : $"Script {number} ran to its end.";
            case "kill":
                if (!vm.IsScriptRunning(number)) return $"Script {number} isn't running.";
                vm.StopScript(number);
                return $"Script {number} stopped.";
            default:
                throw new UsageException();
        }
    }

    /// <summary>A variable by number or name; a word that's neither lists the names that have it in them.</summary>
    private static int? Find(string word, IReadOnlyDictionary<int, string> names, out string matches)
    {
        matches = null;
        if (int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)) return n;
        foreach (var (number, name) in names)
            if (name.Equals(word, StringComparison.OrdinalIgnoreCase)) return number;
        var found = names.Where(p => p.Value.Contains(word, StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Key).Take(40).ToList();
        matches = found.Count == 0 ? $"No variable is named like '{word}'." : string.Join('\n', found.Select(p => $"{p.Key,5} {p.Value}"));
        return null;
    }

    private static string Named(int n, IReadOnlyDictionary<int, string> names, string prefix) =>
        names.TryGetValue(n, out var name) ? $"{prefix}{n} ({name})" : $"{prefix}{n}";

    private string Var(string[] args)
    {
        if (args.Length is 0 or > 2) throw new UsageException();
        if (Find(args[0], VariableNames.Globals, out var matches) is not int n) return matches;
        var state = Vm.State;
        if (args.Length == 2) state[n] = Number(args[1]);
        return $"{Named(n, VariableNames.Globals, "var")} = {state[n]}";
    }

    private string BitVar(string[] args)
    {
        if (args.Length is 0 or > 2) throw new UsageException();
        if (Find(args[0], VariableNames.Bits, out var matches) is not int n) return matches;
        var state = Vm.State;
        if (args.Length == 2) state.SetBit(n, Number(args[1]) != 0);
        return $"{Named(n, VariableNames.Bits, "bit")} = {(state.Bit(n) ? 1 : 0)}";
    }

    private string Camera(string[] args)
    {
        var vm = Vm;
        if (args.Length == 2) vm.SetCameraAt(Number(args[0]), Number(args[1]));
        else if (args.Length != 0) throw new UsageException();
        return $"Camera at {vm.CameraX}, {vm.CameraY}" + (vm.CameraFollows != 0 ? $", following actor {vm.CameraFollows}." : ".");
    }

    private string Pause(string[] args)
    {
        bool pause = args.Length switch
        {
            0 => _game.IsPlaying,
            1 => args[0].ToLowerInvariant() switch
            {
                "on" or "1" => true,
                "off" or "0" => false,
                _ => throw new UsageException(),
            },
            _ => throw new UsageException(),
        };
        if (!_game.IsStarted) return "The game hasn't started: Play boots it.";
        if (pause) _game.Stop();
        else _game.Play();
        return _game.IsPlaying ? "The game goes on." : "The game is paused.";
    }

    private string Debug(string[] args)
    {
        if (args.Length == 1)
        {
            _game.Verbose = args[0].ToLowerInvariant() switch
            {
                "on" or "1" => true,
                "off" or "0" => false,
                _ => throw new UsageException(),
            };
        }
        else if (args.Length != 0) throw new UsageException();
        return $"Verbose trace {(_game.Verbose ? "on" : "off")}.";
    }

    private string Faults(string[] args) =>
        _game.Faults == 0 ? "No script faults." : $"{_game.Faults} script faults; the last: {_game.LastFault}";
}
