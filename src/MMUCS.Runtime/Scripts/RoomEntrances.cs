using System;
using System.Collections.Generic;
using System.Linq;
using MMUCS.Core.Scumm;

namespace MMUCS.Runtime.Scripts;

/// <summary>How the game's code goes into a room (<see cref="RoomEntrances"/>).</summary>
public enum EntranceKind
{
    /// <summary><c>come-out-door obj at x,y</c>, or <c>put-actor ego at-object obj</c> by <c>current-room</c>: the ego comes in at a door object.</summary>
    Door,
    /// <summary><c>put-actor ego at x,y in-room n</c> by <c>current-room n</c>, or before <c>camera-follow ego</c>: the ego is put at a spot.</summary>
    Spot,
    /// <summary><c>current-room n</c> with no ego put there: a close-up or cut scene the ego isn't in.</summary>
    NoEgo,
}

/// <summary>
/// One way into a room found in the game's code: the door <see cref="Object"/> the ego comes in at, or the spot
/// <see cref="X"/>,<see cref="Y"/> it's put at, then where it walks to (<see cref="WalkX"/> −1: nowhere).
/// </summary>
public sealed record RoomEntrance(int Room, EntranceKind Kind, int Object, int X, int Y, int WalkX, int WalkY, ScriptCode From)
{
    public bool WithEgo => Kind != EntranceKind.NoEgo;
}

/// <summary>
/// The ways the game's code enters each room, read once from every script, room's code and object's code: the
/// console's <c>room</c> command goes in as the game would (the ego at a door, or left out of a close-up) instead
/// of ScummVM's way (the ego taken along wherever it stood). Only constant arguments are read: an entrance
/// built from variables isn't found.
/// </summary>
public sealed class RoomEntrances
{
    private const byte PushWord = 0x01, PushVar = 0x02, LoadRoom = 0x9d, LoadRoomWithEgo = 0x9e, WalkActorTo = 0xa0,
        PutActorAtXY = 0xa1, PutActorAtObject = 0xa2, CameraFollow = 0x8d;
    /// <summary>How many instructions either side of <c>current-room</c> a put-actor or walk-actor is looked for.</summary>
    private const int Near = 12;

    private readonly Dictionary<int, List<RoomEntrance>> _byRoom = [];

    private RoomEntrances() { }

    /// <summary>
    /// Reads <paramref name="scripts"/>. <paramref name="objectRoom"/> gives an object's home room (0: none);
    /// <paramref name="ego"/> is the ego's actor number as scripts write it (CMI: Guybrush, 1).
    /// </summary>
    public static RoomEntrances Find(ScriptStore scripts, Func<int, int> objectRoom, int ego = 1)
    {
        var found = new RoomEntrances();
        var seen = new HashSet<(int, EntranceKind, int, int, int, int, int)>();
        foreach (var code in Sources(scripts))
        {
            List<ScriptInstruction> list;
            try { list = ScummScript.Disassemble(code.Code.Span, code.Entry); }
            catch (Exception) { continue; }
            foreach (var e in Read(list, code, objectRoom, ego))
                if (seen.Add((e.Room, e.Kind, e.Object, e.X, e.Y, e.WalkX, e.WalkY)))
                {
                    if (!found._byRoom.TryGetValue(e.Room, out var into)) found._byRoom[e.Room] = into = [];
                    into.Add(e);
                }
        }
        // With the ego first, doors before spots; otherwise in the order found (doors' own code first).
        foreach (var list in found._byRoom.Values)
        {
            var sorted = list.OrderBy(e => (int)e.Kind).ToList();
            list.Clear();
            list.AddRange(sorted);
        }
        return found;
    }

    /// <summary>The ways into <paramref name="room"/>, the best first; empty when no code enters it with constants.</summary>
    public IReadOnlyList<RoomEntrance> Of(int room) => _byRoom.TryGetValue(room, out var list) ? list : [];

    /// <summary>Every code body: objects' code, then rooms' entry, exit and local scripts, then global scripts.</summary>
    private static IEnumerable<ScriptCode> Sources(ScriptStore scripts)
    {
        var rooms = scripts.RoomNumbers.ToArray();
        foreach (int room in rooms)
            foreach (var o in scripts.Objects(room))
                if (o.Verbs.Count > 0)
                    yield return new ScriptCode { Kind = ScriptKind.Object, Number = o.Id, Room = room, Code = o.Code, Entry = o.Verbs.Min(v => v.Offset), Name = o.Name };
        foreach (int room in rooms)
        {
            if (scripts.RoomEntry(room) is { } entry) yield return entry;
            if (scripts.RoomExit(room) is { } exit) yield return exit;
            foreach (int n in scripts.LocalNumbers(room).Order())
                if (scripts.Local(room, n) is { } local) yield return local;
        }
        for (int n = 1; n < scripts.GlobalCount; n++)
            if (scripts.Global(n) is { } global) yield return global;
    }

    private static IEnumerable<RoomEntrance> Read(List<ScriptInstruction> list, ScriptCode from, Func<int, int> objectRoom, int ego)
    {
        int? Const(int i) => i >= 0 && i < list.Count && list[i].Opcode == PushWord && list[i].HasOperand ? list[i].Operand : null;
        bool IsEgo(int i) => Const(i) == ego || (i >= 0 && i < list.Count && list[i].Opcode == PushVar && list[i].Operand == EngineVars.Ego);
        bool IsRoom(int i, int room) => Const(i) == room
            || (i >= 0 && i < list.Count && list[i].Opcode == PushVar && list[i].Operand == EngineVars.Room);
        int RoomOf(int obj) { try { return objectRoom(obj); } catch (Exception) { return 0; } }

        for (int i = 0; i < list.Count; i++)
        {
            var ins = list[i];
            if (ins.Opcode == LoadRoomWithEgo)
            {
                if (Const(i - 3) is not int obj || RoomOf(obj) is not (> 0 and var room)) continue;
                int x = Const(i - 2) ?? -1, y = Const(i - 1) ?? -1;
                yield return new RoomEntrance(room, EntranceKind.Door, obj, 0, 0, x, x == -1 ? -1 : y, from);
            }
            else if (ins.Opcode == LoadRoom && Const(i - 1) is int room and > 0)
            {
                RoomEntrance put = null;
                // Back to the last room change, and a little way on, for the ego being put there.
                for (int j = i - 2; j >= Math.Max(0, i - Near) && put == null && list[j].Opcode is not (LoadRoom or LoadRoomWithEgo); j--)
                    put = Put(j, room);
                for (int j = i + 1; j < Math.Min(list.Count, i + Near) && put == null && list[j].Opcode is not (LoadRoom or LoadRoomWithEgo); j++)
                    put = Put(j, room);
                if (put == null) { yield return new RoomEntrance(room, EntranceKind.NoEgo, 0, 0, 0, -1, -1, from); continue; }
                // Then the ego walking on from there.
                for (int j = i + 1; j < Math.Min(list.Count, i + Near) && list[j].Opcode is not (LoadRoom or LoadRoomWithEgo); j++)
                    if (list[j].Opcode == WalkActorTo && IsEgo(j - 3) && Const(j - 2) is int wx && Const(j - 1) is int wy)
                    {
                        put = put with { WalkX = wx, WalkY = wy };
                        break;
                    }
                yield return put;
            }
            else if (ins.Opcode == CameraFollow && IsEgo(i - 1))
            {
                // camera-follow ego starts the ego's room if it isn't the current one: put the ego in a room, then follow it.
                for (int j = i - 2; j >= Math.Max(0, i - Near) && list[j].Opcode is not (LoadRoom or LoadRoomWithEgo or CameraFollow); j--)
                {
                    if (list[j].Opcode == PutActorAtXY && IsEgo(j - 4) && Const(j - 3) is int x && Const(j - 2) is int y && Const(j - 1) is int into and > 0)
                    {
                        yield return new RoomEntrance(into, EntranceKind.Spot, 0, x, y, -1, -1, from);
                        break;
                    }
                }
            }
        }

        RoomEntrance Put(int j, int room)
        {
            if (list[j].Opcode == PutActorAtObject && IsEgo(j - 2) && Const(j - 1) is int obj && RoomOf(obj) == room)
                return new RoomEntrance(room, EntranceKind.Door, obj, 0, 0, -1, -1, from);
            if (list[j].Opcode == PutActorAtXY && IsEgo(j - 4) && Const(j - 3) is int x && Const(j - 2) is int y && IsRoom(j - 1, room))
                return new RoomEntrance(room, EntranceKind.Spot, 0, x, y, -1, -1, from);
            return null;
        }
    }
}
