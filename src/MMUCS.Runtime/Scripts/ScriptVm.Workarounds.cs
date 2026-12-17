using System;

namespace MMUCS.Runtime.Scripts;

/// <summary>
/// Fixes for bugs in COMI's own scripts: ScummVM's enhancements for the game (the ones it has for COMI, all of
/// them; ScummVM keeps them behind its Enhancements options, here they're always on), each where ScummVM makes it
/// and on the same conditions. ScummVM's script offsets count the script's 8-byte header; these don't.
/// </summary>
public sealed partial class ScriptVm
{
    private const byte JumpOpcode = 0x66;

    /// <summary>
    /// ScummVM <c>o6_startScript</c> (audio): in the theater, after greasing the cannonballs, the juggling show cuts
    /// from backstage (room 18) to the stage (19) with global 168, and script 29, which sets each room's music, doesn't
    /// run: the muffled backstage music plays on under the unmuffled drum fill (seqDropBalls, 2225). When global 168 starts 118
    /// on the stage, the stage's music (stateJuggling, 1278) is set as script 29 would.
    /// </summary>
    private void OnStartScript(ScriptSlot s, int script)
    {
        if (CurrentRoom == 19 && s.Kind == ScriptKind.Global && s.Number == 168 && script == 118)
            SoundKludge?.Invoke([ComiMusicSetState, 1278]);
    }

    /// <summary>
    /// ScummVM <c>o6_beginOverride</c> (audio): Esc before "Any last words, Threepwood?" on the Sea Cucumber skips
    /// the seqAttack (2277) that sends the monkeys' music (2275) to its end, so it plays on for ever and the plank's
    /// music never comes. When the plank's cutscene (global 251 in room 37) begins its override (ScummVM's 0x1A) with
    /// 2275 still playing, seqAttack is played as the dialogue would have.
    /// </summary>
    private void OnBeginOverride(ScriptSlot s)
    {
        if (s.Kind == ScriptKind.Global && s.Number == 251 && CurrentRoom == 37 && s.Pc == 0x12 && MusicRunning?.Invoke(2275) == true)
            SoundKludge?.Invoke([ComiMusicSetSequence, 2277]);
    }

    /// <summary>
    /// ScummVM <c>o6_soundKludge</c> (game-breaking): room 11's local 2016 waits for a sound in a loop with no
    /// break-here, so the game stops until the sound has played out. A sound-kludge there followed straight by a
    /// jump (the loop's) breaks, so the loop waits a frame at a time.
    /// </summary>
    private void OnSoundKludge(ScriptSlot s)
    {
        if (CurrentRoom == 11 && s.Kind == ScriptKind.Local && s.Number == 2016 && s.Code is { } code && s.Pc < code.Code.Length && code.Code.Span[s.Pc] == JumpOpcode)
            BreakHere();
    }

    /// <summary>
    /// Not one of ScummVM's (it has the bug too): draw-inventory (global 47, and its copy 150 in the chicken room)
    /// draws an animated icon (class 18, the scripts' [146]) in state var514, 3 to 6, and steps var514 every second
    /// animated icon it draws (bit323), meaning to step it every second frame. With one such icon on the page it does;
    /// with more, the one counter is stepped by each, so each icon skips states (four of them see only 3 and 5) and
    /// they all go faster. Here every animated icon in a frame is drawn in the state the first one was, and var514
    /// and bit323 are put back before each later one, so they step once a frame, as with one icon.
    /// </summary>
    private int OnBlastObject(ScriptSlot s, int obj, int image)
    {
        if (s.Kind != ScriptKind.Global || s.Number is not (47 or 150) || !State.Objects.IsObject(obj) ||
            !State.Objects.HasClass(obj, AnimatedIconClass)) return image;
        if (_iconStep is not { } step)
        {
            _iconStep = (State[IconStateVar], State.Bit(IconStepBit));
            return image;
        }
        State[IconStateVar] = step.State;
        State.SetBit(IconStepBit, step.Bit);
        return step.State;
    }

    /// <summary>
    /// Not one of ScummVM's (the 16:9 view's): room 86's snow cone stand puts Guybrush, in his close-up costume 435, 350 px
    /// into the 640 screen (local 2031 as he's handed a snow cone, and 2034: <c>put-actor 1 at camera-pos-x - 320 + 350,444</c>),
    /// drawn to line up with the stand at the carnival's right end, where ScummVM's camera stops at the room's edge less
    /// half the screen (1056). The wider view stops further in (949), so he was put 107 px left of the stand. Those puts
    /// are made from the 640 screen at the edge the view is held at (<see cref="ScreenCameraX"/>) instead.
    /// </summary>
    private int OnPutActor(ScriptSlot s, int x)
    {
        if (CurrentRoom != 86 || s.Kind != ScriptKind.Local || s.Number is not (2031 or 2034)) return x;
        return x + ScreenCameraX - State[EngineVars.CameraPosX];
    }

    /// <summary>
    /// Not one of ScummVM's (a mod's, <see cref="SongInEveryLanguage"/>): after the battle with the Rottingham, global 319 in
    /// room 52 (gb-deck) goes on to Bill's "It was a rousing battle, Cap'n!" and the pirate song (it chains to 317, which
    /// starts the lyrics, 316) only <c>if (language == 0)</c>; in the other languages it skips them, the lyrics being
    /// English only. With the mod on, 319 reads <c>language</c> as 0, so the song is sung (in English: it's in the music)
    /// with its lines in the text's language where language.tab has them.
    /// </summary>
    private int OnPushVariable(ScriptSlot s, int variable) =>
        SongInEveryLanguage && variable == EngineVars.Language && s.Kind == ScriptKind.Global && s.Number == 319 ? 0 : State.Read(variable);

    private const int ForeignPlacard = 1367, ForeignPlacardText = 2006, ChapterTitle = 121;

    /// <summary>
    /// Not one of ScummVM's (MMUCS's text language can change as the game plays): the scripts check <c>language</c> as a
    /// room opens, so a change shows from the next room on. In the rooms where that check changes what's on screen, it's
    /// done again now:
    /// <list type="bullet">
    /// <item>Room 87 (easyhard, the difficulty choice): local 2002 puts foreign-placard-object (1367) in state 1, a blank
    /// card over the background's English, and starts local 2006, which blasts the text over it.</item>
    /// <item>The chapter title cards (rooms 4–8 and 88): their local 2002 starts global 121, which blasts the chapter's title
    /// (the card's own is in English).</item>
    /// </list>
    /// </summary>
    public void LanguageChanged()
    {
        bool foreign = Language != 0;
        if (CurrentRoom == 87)
        {
            State.Objects.SetState(ForeignPlacard, foreign ? 1 : 0);
            DrawnOver(ForeignPlacard);
            Toggle(ForeignPlacardText);
        }
        else if (CurrentRoom is >= 4 and <= 8 or 88) Toggle(ChapterTitle);

        void Toggle(int script)
        {
            if (!foreign) StopScript(script);
            else if (!IsScriptRunning(script)) RunScript(script);
        }
    }

    /// <summary>
    /// Not one of ScummVM's (the 16:9 view's): the click script (global 34) opens the verb coin only for a click inside the
    /// 640 screen around the camera (<c>click-x</c> within <c>camera-pos-x ± 640 / 2</c>, on the room and in the inventory;
    /// the script's only 640s), so held beside it, in the wider view, nothing opened. There it's the view's width.
    /// </summary>
    private int OnPushScreenWidth(ScriptSlot s) =>
        s.Kind == ScriptKind.Global && s.Number == 34 ? ScreenWidth + 2 * ViewSides : ScreenWidth;

    /// <summary>
    /// Not one of ScummVM's (the 16:9 view's): the verb coin (globals 42 and 43, as the button is held) is kept 60 px inside
    /// the 640 screen around the camera (<c>local3 = camera-pos-x + 580 - 640 / 2</c>, then <c>+ 60</c>, the limits var318 is
    /// clamped to), which in the wider view is an invisible box: clicked beside it, the coin opened short of the pointer. Those
    /// two limits are moved out by the view's width past the screen each side (<see cref="ViewSides"/>), as far as the room
    /// goes, never in from the game's own.
    /// </summary>
    private int OnStore(ScriptSlot s, int variable, int value)
    {
        if (s.Kind != ScriptKind.Global) return value;
        if (variable == ExitLabelX && s.Number == 39) return OnExitLabelX(value);
        if (variable != CoinLimit || s.Number is not (42 or 43)) return value;
        int sides = ViewSides;
        if (sides <= 0) return value;
        int camera = State[EngineVars.CameraPosX], width = State[EngineVars.RoomWidth];
        return value > camera
            ? Math.Max(value, Math.Min(value + sides, width - CoinMargin))
            : Math.Min(value, Math.Max(value - sides, CoinMargin));
    }

    /// <summary>The verb coin scripts' local3, which holds each limit across in turn, and how far in from the screen's edges they are.</summary>
    private const int CoinLimit = unchecked((int)VmState.LocalFlag) | 3, CoinMargin = 60;

    /// <summary>
    /// Not one of ScummVM's (the 16:9 view's): the exit label, the name the cursor script (global 39) blasts beside an exit's
    /// arrow, is kept 40 px inside the 640 screen (its x in local1: <c>if (local1 &lt; 40) local1 = 40</c>, and
    /// <c>640 - 40</c> on the right, in each of its three places), so over an exit beside the screen (the town's map exit) it
    /// stayed at the screen's edge, away from the arrow. The clamp is the store of 40 straight after a store of local1
    /// below it, or of 600 straight after one above (its y's clamps are local2's): there, the x as it was, kept the same
    /// 40 px inside the wider view (<see cref="ViewSides"/>).
    /// </summary>
    private int OnExitLabelX(int value)
    {
        int before = _exitLabelX;
        _exitLabelX = value;
        if (ViewSides is var sides && sides <= 0) return value;
        if (value == ExitLabelMargin && before < value) return _exitLabelX = Math.Max(before, ExitLabelMargin - sides);
        if (value == ScreenWidth - ExitLabelMargin && before > value) return _exitLabelX = Math.Min(before, ScreenWidth - ExitLabelMargin + sides);
        return value;
    }

    /// <summary>What global 39 last stored in its local1 (the exit label's x on the screen).</summary>
    private int _exitLabelX;

    /// <summary>Global 39's local1, the exit label's x, and how far inside the screen it keeps it.</summary>
    private const int ExitLabelX = unchecked((int)VmState.LocalFlag) | 1, ExitLabelMargin = 40;

    /// <summary>The state the frame's first animated inventory icon was drawn in, and bit323 then; none until one is.</summary>
    private (int State, bool Bit)? _iconStep;

    private const int AnimatedIconClass = 18, IconStateVar = 514, IconStepBit = 323;

    private const int ComiMusicSetState = 0x1000, ComiMusicSetSequence = 0x1001;
}
