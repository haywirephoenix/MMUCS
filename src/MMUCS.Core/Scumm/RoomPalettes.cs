using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace MMUCS.Core.Scumm;

/// <summary>
/// The palette each costume and object image is drawn in. A COMI room has several palettes (PALS);
/// it opens in palette 0 and a script switches with "room palette N" before it shows what belongs to
/// that palette, then switches back: skulisle's script 406 sets palette 1, dresses actor 29 in costume
/// 381, and sets palette 0 once it's gone; stancrpt shows stans-office in palette 1; the credits show
/// page k in palette k − 1. So a costume a script dresses an actor in, or an object it turns on, after
/// "room palette N" (N &gt; 0) is drawn in palette N in that room, and so is what the scripts it starts
/// then do (the banjo duel's close-ups, started by script 216 in palette 1); so is an object turned on
/// just before the switch (smglcave's cave-dark-anim-object). Loading a room puts its palette 0 back.
/// Everything else is in palette 0.
/// <para>
/// A costume is drawn in the palettes of the room it's kept in, unless the scripts show it only in another (<see cref="ShownIn"/>):
/// global script 226 loads room 14 (fortbase) and dresses actor 12 in the ship, costume 169, which room 30 (voodoo-i) keeps.
/// Its pixels are the room palette's indices as they are (a passthrough costume), so it's drawn, exported and has its mod
/// cels matched in room 14's colours; in room 30's it was orange and olive. A costume with its own colours (RGBS) keeps them.
/// </para>
/// </summary>
public sealed partial class RoomPalettes
{
    [GeneratedRegex(@"^room palette (\d+)$")]
    private static partial Regex NewPalette();
    [GeneratedRegex(@"^state-of ([\w-]+) is (\d+)$")]
    private static partial Regex SetState();
    [GeneratedRegex(@"^actor .+ costume (\d+)$")]
    private static partial Regex SetCostume();
    [GeneratedRegex(@"^current-room (\d+)$")]
    private static partial Regex CurrentRoom();
    [GeneratedRegex(@"^(?:break-here|wait-for)")]
    private static partial Regex Wait();
    [GeneratedRegex(@"^(?:start-script|start-script-quick|chain-script)\b(?: [a-z]+)* (\d+)\b")]
    private static partial Regex StartScript();

    private static readonly ConditionalWeakTable<ScummBlock, RoomPalettes> Cache = [];

    private readonly Dictionary<(int Room, int Costume), int> _costumes = [];
    private readonly Dictionary<(int Room, string Name), int> _objects = [];
    private readonly Dictionary<int, int> _shownIn = [];
    private readonly Dictionary<int, ScummBlock> _rooms = [];

    /// <summary>
    /// The room whose palettes costume <paramref name="costume"/> is drawn in when that isn't the room it's kept in: the room
    /// the scripts load before they dress an actor in it, where every script that dresses one in it loads a room first (one
    /// that doesn't shows it in its own room or, a global script, in any) and none loads the room it's kept in. Null otherwise:
    /// Guybrush's costumes, which global scripts dress him in wherever he is, stay in their own room's.
    /// </summary>
    public int? ShownIn(int? costume) => costume is int c && _shownIn.TryGetValue(c, out int room) ? room : null;

    /// <summary>The LFLF of room <paramref name="room"/> (its first copy, where both discs have it), or null.</summary>
    public ScummBlock Room(int room) => _rooms.GetValueOrDefault(room);

    /// <summary>The palette costume <paramref name="costume"/> is drawn in in room <paramref name="room"/> (0 unless a
    /// script shows it in another).</summary>
    public int Costume(int room, int? costume)
    {
        return costume is int c && _costumes.TryGetValue((room, c), out int p) ? p : 0;
    }

    /// <summary>The palette an object image of room <paramref name="room"/> is drawn in.</summary>
    public int Object(int room, string name)
    {
        return name != null && _objects.TryGetValue((room, name), out int p) ? p : 0;
    }

    /// <summary>The palette <paramref name="obj"/> of <paramref name="room"/> is drawn in.</summary>
    public int Object(RoomModel room, RoomObject obj)
    {
        return room == null || obj == null ? 0 : Object(room.RoomNo, obj.Name);
    }

    /// <summary>The palettes of the game <paramref name="any"/> belongs to (read once per game).</summary>
    public static RoomPalettes For(ScummBlock any)
    {
        if (any == null) return new RoomPalettes();
        var root = any;
        while (root.Parent != null) root = root.Parent;
        lock (Cache)
        {
            if (Cache.TryGetValue(root, out var cached)) return cached;
            var result = new RoomPalettes();
            try { result.Read(root); }
            catch { /* what was read so far stands */ }
            Cache.AddOrUpdate(root, result);
            return result;
        }
    }

    private sealed record Script(ScriptEntry Entry, int Room);

    private void Read(ScummBlock root)
    {
        var globals = new Dictionary<int, Script>();
        var locals = new Dictionary<(int Room, int No), Script>();
        var withSwitch = new List<Script>();
        // Each costume's rooms loaded before a script dresses an actor in it, and the costumes a script dresses one in
        // without loading a room first: a room's own script shows it in its room, a global one in whatever room the game is in.
        var loaded = new Dictionary<int, List<int>>();
        var unloaded = new HashSet<int>();
        var kept = new Dictionary<int, int>();
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            int room = RoomScripts.RoomNo(lflf) ?? -1;
            _rooms.TryAdd(room, lflf);
            foreach (var akos in lflf.Children)
                if (akos.Tag == ScummTag.AKOS && RoomActors.CostumeNumber(akos) is int c && c > 0) kept.TryAdd(c, room);
            foreach (var e in RoomScripts.List(lflf))
            {
                foreach (var (costume, then) in RoomActors.CostumesAfterLoadRoom(e.Block.DataSpan))
                {
                    if (then is int r)
                    {
                        if (!loaded.TryGetValue(costume, out var rooms)) loaded[costume] = rooms = [];
                        if (!rooms.Contains(r)) rooms.Add(r);
                    }
                    else unloaded.Add(costume);
                }
                var s = new Script(e, room);
                if (e.Group == "Global" && e.Title.StartsWith("Global script ") && int.TryParse(e.Title[14..], out int g)) globals.TryAdd(g, s);
                else if (e.Group == "Local" && int.TryParse(e.Title[13..], out int l)) locals.TryAdd((room, l), s);
                if (SwitchesPalette(e.Block.DataSpan)) withSwitch.Add(s);
            }
        }

        foreach (var (costume, rooms) in loaded)
            if (!unloaded.Contains(costume) && kept.TryGetValue(costume, out int home) && !rooms.Contains(home) && _rooms.ContainsKey(rooms[0]))
                _shownIn[costume] = rooms[0];

        var done = new HashSet<(ScriptEntry, int, int)>();
        var shownAt0 = new HashSet<(int Room, string Name)>();
        // A global script runs in the room the game is in; a local one in its own.
        void Run(Script s, int palette, int room)
        {
            if (s == null || !done.Add((s.Entry, palette, room))) return;
            List<ScriptLine> lines;
            try { lines = RoomScripts.Decompile(s.Entry); }
            catch { return; }
            // Objects turned on since the last wait, in the same block.
            var turnedOn = new List<string>();
            int turnedOnIndent = -1;
            // A switch inside a block holds to its end ("if (bit77) { room palette 1 … }" in stancrpt): the
            // palette to go back to, by the indent the block's lines have.
            var scopes = new Stack<(int Indent, int Restore)>();
            foreach (var line in lines)
            {
                string t = line.Text.Trim();
                while (scopes.Count > 0 && line.Indent < scopes.Peek().Indent) palette = scopes.Pop().Restore;
                if (line.Indent != turnedOnIndent) turnedOn.Clear();
                if (NewPalette().Match(t) is { Success: true } np)
                {
                    scopes.Push((line.Indent, palette));
                    palette = int.Parse(np.Groups[1].Value);
                    if (palette > 0) foreach (var name in turnedOn) _objects.TryAdd((room, name), palette);
                    turnedOn.Clear();
                }
                else if (CurrentRoom().Match(t) is { Success: true } cr)
                {
                    room = int.Parse(cr.Groups[1].Value);
                    palette = 0;
                    turnedOn.Clear();
                }
                else if (Wait().IsMatch(t)) turnedOn.Clear();
                else if (SetState().Match(t) is { Success: true } ss && ss.Groups[2].Value != "0")
                {
                    if (palette > 0) _objects.TryAdd((room, ss.Groups[1].Value), palette);
                    else
                    {
                        turnedOn.Add(ss.Groups[1].Value);
                        turnedOnIndent = line.Indent;
                        shownAt0.Add((room, ss.Groups[1].Value));
                    }
                }
                else if (palette <= 0) continue;
                else if (SetCostume().Match(t) is { Success: true } sc) _costumes.TryAdd((room, int.Parse(sc.Groups[1].Value)), palette);
                else if (StartScript().Match(t) is { Success: true } st && int.TryParse(st.Groups[1].Value, out int no))
                {
                    if (no >= 2000) Run(locals.GetValueOrDefault((room, no)), palette, room);
                    else if (globals.GetValueOrDefault(no) is { } g) Run(g, palette, room);
                }
            }
        }
        foreach (var s in withSwitch) Run(s, 0, s.Room);
        Companions(root, withSwitch, shownAt0);
    }

    /// <summary>
    /// The objects a room's scripts turn on alongside ones shown in palette N (N &gt; 0) are shown in N too, when the script
    /// doesn't switch palettes itself and turns on nothing shown in another: stancrpt's entry sets palette 1 for Stan's office
    /// and turns on the paper there, and his office cutscenes (local scripts 2007 and 2008, started from Stan) turn on the
    /// paper and the desk; nothing in the room sets palette 0 again, so the desk is in palette 1. <paramref name="shownAt0"/>
    /// holds the objects the scripts that switch turn on while the room is in palette 0 (stancrpt's coffins).
    /// </summary>
    private void Companions(ScummBlock root, List<Script> withSwitch, HashSet<(int Room, string Name)> shownAt0)
    {
        shownAt0.ExceptWith(_objects.Keys);
        var rooms = _objects.Where(o => o.Value > 0).Select(o => o.Key.Room).ToHashSet();
        var switching = withSwitch.Select(s => s.Entry).ToHashSet();
        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            int room = RoomScripts.RoomNo(lflf) ?? -1;
            if (!rooms.Contains(room)) continue;
            foreach (var e in RoomScripts.List(lflf))
            {
                if (e.Group is not ("Local" or "Object") || switching.Contains(e)) continue;
                List<ScriptLine> lines;
                try { lines = RoomScripts.Decompile(e); }
                catch { continue; }
                var turnedOn = lines.Select(l => SetState().Match(l.Text.Trim())).Where(m => m.Success && m.Groups[2].Value != "0")
                    .Select(m => m.Groups[1].Value).Distinct().ToList();
                var known = turnedOn.Where(n => _objects.ContainsKey((room, n))).Select(n => _objects[(room, n)]).Distinct().ToList();
                if (known is not [int palette and > 0] || turnedOn.Any(n => shownAt0.Contains((room, n)))) continue;
                foreach (var name in turnedOn) _objects.TryAdd((room, name), palette);
            }
        }
    }

    /// <summary>Whether the code holds a roomOps newPalette (0xAB 0x5C): only those scripts are decompiled.</summary>
    private static bool SwitchesPalette(ReadOnlySpan<byte> code)
    {
        for (int i = 0; i + 1 < code.Length; i++)
            if (code[i] == 0xAB && code[i + 1] == 0x5C) return true;
        return false;
    }
}
