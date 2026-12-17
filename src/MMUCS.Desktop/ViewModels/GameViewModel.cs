using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core.Diagnostics;
using MMUCS.Core;
using MMUCS.Core.Fonts;
using MMUCS.Core.Imaging;
using MMUCS.Core.Scumm;
using MMUCS.Desktop.Services;
using MMUCS.Player;
using MMUCS.Runtime;

namespace MMUCS.Desktop.ViewModels;

/// <summary>
/// The game window hosting the player: it passes the window's input and time to the running game
/// (MMUCS.Runtime) and takes a new <see cref="Frame"/> from the player (MMUCS.Player) whenever the game changes,
/// for the canvas to draw. With <see cref="RunScripts"/> (the default) that's the game run by its own scripts
/// (<see cref="ScriptedGame"/>, shown by <see cref="ScriptedView"/>); without, the hand-written stand-ins
/// (<see cref="GameState"/>: a hotspot, the verb coin and the inventory). The font the game's text is drawn in
/// is the app's choice, kept in the settings.
/// </summary>
public sealed partial class GameViewModel : ObservableObject, IDisposable
{
    private MediaEngine _sound;
    private bool _disposed;
    private readonly string _gameFile;
    private GlyphFont[] _gameFonts;
    private bool _wasCaptured, _wasVideo;

    /// <param name="gameFile">The game file opened, whose NUT fonts the game's text is drawn in (none without it).</param>
    /// <param name="settings">Where the font choice is kept (shared with the media player).</param>
    /// <param name="modsInBackground">
    /// Costumes' mod cels are read on workers while the game plays (<see cref="ScriptedGame.CostumeModsInBackground"/>), and each
    /// room's costumes loaded on entering it; off, each costume carries its mods from its first frame (read in the engine's step).
    /// </param>
    public GameViewModel(ScummBlock root, string gameFile = null, AppSettings settings = null, bool modsInBackground = true)
    {
        _gameFile = gameFile;
        Scripted.CostumeModsInBackground = modsInBackground;
        View = new GameView(Game);
        ScriptedView = new ScriptedView(Scripted) { RenderActorsOnWorkers = true, PreloadRooms = modsInBackground };
        // A save's thumbnail: the page as last shown (before the F1 menu draws itself, or at F6), drawn on a worker.
        Scripted.TakeThumbnail = () => Frame?.PagePngAsync(ScriptedGame.ThumbnailWidth, ScriptedGame.ThumbnailHeight);
        Fonts = new FontChooser(settings);
        _settings = settings;
        Scripted.SmoothCamera = SmoothCamera = settings?.SmoothCamera ?? true;
        Scripted.SmoothWalk = SmoothWalk = settings?.SmoothWalk ?? true;
        ScriptedView.FullSizeActors = SmoothScaling = settings?.SmoothScaling ?? true;
        MMUCS.Player.Rooms.HiResActor.EvenTint = EvenActorTint = settings?.EvenActorTint ?? true;
        ScriptedView.HiResMinScale = settings?.HiResMinScale ?? ScriptedView.DefaultHiResMinScale;
        Mods = new ModsViewModel(gameFile, settings, this);
        Console = new GameConsoleViewModel(new DebugConsole(Scripted), Scripted);
        ShowInfo = settings?.ShowInfo ?? true;
        Fonts.Changed += () => { ApplyFont(); Refresh(); };
        Game.Changed += OnChanged;
        Scripted.Changed += OnChanged;
        Scripted.MouseWarped += () => MouseWarped?.Invoke();
        ScriptedView.Changed += OnChanged;
        Refresh();
        Loading = LoadAsync(Task.WhenAll(Game.LoadAsync(root), LoadFontsAsync(), LoadScriptsAsync(root), StartSoundAsync(), ReadModsAsync()));
    }

    /// <summary>Once everything's in, Play can start the game.</summary>
    private async Task LoadAsync(Task parts)
    {
        try { await parts; }
        catch (Exception ex) { Log.Warn($"Game window: {ex.Message}"); } // each part says what failed
        IsLoaded = true;
        LoadingText = null;
        Refresh();
    }

    /// <summary>Whether the game, its fonts, sound and mods are in: Play waits for it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    public partial bool IsLoaded { get; private set; }

    /// <summary>What's loading, for the hint while it does.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    public partial string LoadingText { get; private set; } = "Loading the game…";

    /// <summary>
    /// Reads the image mods' sheets on workers before the game can start (their layouts and pictures' sizes, not their pixels),
    /// saying how far it is, so the game doesn't read them as it first shows each costume and room.
    /// </summary>
    private async Task ReadModsAsync()
    {
        if (_gameFile == null || GameMods.Folder(_gameFile) is not { } folder || !System.IO.Directory.Exists(folder)) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            int images = await Task.Run(() => ModSheets.ReadAll(_gameFile, (done, of) =>
                Dispatcher.UIThread.Post(() => { if (!IsLoaded) LoadingText = $"Reading the mods… {done} of {of} folders"; })));
            if (images > 0)
                Log.Info($"Game mods: {images} images on sheets read in {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds:F1} s");
        }
        catch (Exception ex) { Log.Warn($"Game mods: {ex.Message}"); }
    }

    /// <summary>Opens the sound output on a worker thread (the game's videos play their sound through it).</summary>
    private async Task StartSoundAsync()
    {
        var sound = await Task.Run(() => new MediaEngine());
        if (_disposed)
        {
            sound.Dispose();
            return;
        }
        _sound = sound;
        Scripted.SetAudio(sound.Mixer, sound.Output);
    }

    /// <summary>Whether a script's video is playing (Esc skips it).</summary>
    public bool IsVideoPlaying => RunScripts && Scripted.IsVideoPlaying;

    /// <summary>Ends the playing video; the cutscene it was in is skipped too, as the game does.</summary>
    public void SkipVideo() => Scripted.SkipVideo();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Console.Dispose();
        Scripted.Dispose();
        _sound?.Dispose();
        Frame = null;
    }

    /// <summary>The game run by its own scripts.</summary>
    public ScriptedGame Scripted { get; } = new();

    /// <summary>What shows it.</summary>
    public ScriptedView ScriptedView { get; }

    /// <summary>Whether the window plays the game's scripts (on) or the hand-written stand-ins (off). Switching stops the game.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    public partial bool RunScripts { get; set; } = true;

    private readonly AppSettings _settings;

    /// <summary>The game's camera eases instead of stepping as SCUMM's does (kept in the settings).</summary>
    [ObservableProperty]
    public partial bool SmoothCamera { get; set; }

    /// <summary>Whether the status line shows, in its debug box over the game's top left (kept in the settings).</summary>
    [ObservableProperty]
    public partial bool ShowInfo { get; set; }

    /// <summary>
    /// Whether the frame graph (<see cref="Controls.FrameGraph"/>) shows, in its debug box under the status line's, and the frame timing is logged every
    /// two seconds (<see cref="Controls.FrameStats"/>; the Options' Frame graph, Ctrl+F). The window applies it.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowFrameInfo { get; set; }

    /// <summary>Whether the window fills the screen, borderless and without its toolbar (the Full screen button, F11).</summary>
    [ObservableProperty]
    public partial bool IsFullScreen { get; set; }

    partial void OnIsFullScreenChanged(bool value)
    {
        if (value) ShowToast("Press F11 to exit full screen", 3);
    }

    /// <summary>The Mods view: the mods beside the game and those a repository offers, to install, update and switch.</summary>
    public ModsViewModel Mods { get; }

    /// <summary>Whether the Mods view is shown over the game (the game pauses while it is).</summary>
    [ObservableProperty]
    public partial bool ShowMods { get; set; }

    partial void OnShowModsChanged(bool value)
    {
        if (!value) return;
        if (IsPlaying) Pause();
        Mods.Shown();
    }

    /// <summary>The debug console (F12): ScummVM-named commands that read and change the running game, over the app's log.</summary>
    public GameConsoleViewModel Console { get; }

    /// <summary>Whether the debug console is shown over the game (F12). The game goes on meanwhile (its pause command stops it).</summary>
    [ObservableProperty]
    public partial bool ShowConsole { get; set; }

    /// <summary>Reads the mods beside the game again (one was installed, updated or switched), so the game shows them now.</summary>
    public void ReloadMods()
    {
        Scripted.ReloadMods();
        ScriptedView.ReloadMods();
        Refresh();
        Services.ModsChanged.Raise(_gameFile); // the main window's viewers read them again too
    }

    /// <summary>Walking actors glide between frames instead of stepping as SCUMM's do, with the smooth camera (kept in the settings).</summary>
    [ObservableProperty]
    public partial bool SmoothWalk { get; set; }

    /// <summary>
    /// Scaled actors drawn from their full-size frame, scaled as they're drawn, instead of shrunk by the engine's scale
    /// table, whose skipped rows change at every step (kept in the settings).
    /// </summary>
    [ObservableProperty]
    public partial bool SmoothScaling { get; set; }

    /// <summary>
    /// Hi-res actors tinted as a whole by the room's light (<see cref="MMUCS.Player.Rooms.HiResActor.EvenTint"/>), not colour by
    /// colour as the game draws them: a room lighting only some of an actor's colours (Lafoot at night) left patches across
    /// the smooth art (kept in the settings).
    /// </summary>
    [ObservableProperty]
    public partial bool EvenActorTint { get; set; }

    /// <summary>The languages the lines can be spoken in: the game's own, and each "_languages" folder with voice bundles or videos.</summary>
    public System.Collections.ObjectModel.ObservableCollection<GameLanguages.Language> AudioLanguages { get; } = [];

    /// <summary>The languages the text can be in: the game's own, and each "_languages" folder with a language.tab.</summary>
    public System.Collections.ObjectModel.ObservableCollection<GameLanguages.Language> TextLanguages { get; } = [];

    /// <summary>The language the lines are spoken in, from the next line on (kept in the settings by name).</summary>
    [ObservableProperty] public partial GameLanguages.Language AudioLanguage { get; set; }

    /// <summary>The language the game's text is in, from the next line shown on (kept in the settings by name).</summary>
    [ObservableProperty] public partial GameLanguages.Language TextLanguage { get; set; }

    /// <summary>Whether there's another language to pick for each: the lists are off with the game's own alone.</summary>
    public bool HasAudioLanguages => AudioLanguages.Count > 1;
    public bool HasTextLanguages => TextLanguages.Count > 1;

    public string AudioLanguageHelp => "The language the lines and videos are spoken in. A change takes over at once: a line being spoken goes on in the new language as far through, and a video's sound where the video is. A line or video it has no sound for plays the game's. " + LanguageHelp;

    public string TextLanguageHelp => "The language the text is in, from the next line shown on; it can differ from the speech's. A line it has no text for shows the game's. " + LanguageHelp;

    private string LanguageHelp => $"Other languages go in {GameLanguages.Folder(_gameFile) ?? "_languages beside the game"}: a folder named after each " +
                                   "(Spanish, German, …) holding that release's resource/language.tab (its text), voxdisk1.bun and voxdisk2.bun (its speech) and .san videos (their sound; mprobe san --sound-only strips their pictures, which aren't used), or all of it packed by mprobe language-pack into <Language>.mpak there.";

    private bool _listingLanguages;

    /// <summary>Fills the language lists from the game's, picking the settings' choices (the game's own when they're gone).</summary>
    private void ListLanguages()
    {
        _listingLanguages = true;
        AudioLanguages.Clear();
        TextLanguages.Clear();
        foreach (var language in Scripted.Languages)
        {
            if (language.IsOwn || language.HasAudio) AudioLanguages.Add(language);
            if (language.IsOwn || language.HasText) TextLanguages.Add(language);
        }
        AudioLanguage = AudioLanguages.FirstOrDefault(l => !l.IsOwn && l.Name == _settings?.AudioLanguage) ?? AudioLanguages.FirstOrDefault();
        TextLanguage = TextLanguages.FirstOrDefault(l => !l.IsOwn && l.Name == _settings?.TextLanguage) ?? TextLanguages.FirstOrDefault();
        _listingLanguages = false;
        OnPropertyChanged(nameof(HasAudioLanguages));
        OnPropertyChanged(nameof(HasTextLanguages));
    }

    partial void OnAudioLanguageChanged(GameLanguages.Language value)
    {
        if (value == null) return;
        Scripted.AudioLanguage = value;
        if (_listingLanguages || _settings == null) return;
        _settings.AudioLanguage = value.IsOwn ? null : value.Name;
        _settings.Save();
    }

    partial void OnTextLanguageChanged(GameLanguages.Language value)
    {
        if (value == null) return;
        Scripted.TextLanguage = value;
        if (_listingLanguages || _settings == null) return;
        _settings.TextLanguage = value.IsOwn ? null : value.Name;
        _settings.Save();
    }

    partial void OnEvenActorTintChanged(bool value)
    {
        MMUCS.Player.Rooms.HiResActor.EvenTint = value;
        if (_settings != null && _settings.EvenActorTint != value)
        {
            _settings.EvenActorTint = value;
            _settings.Save();
        }
        Refresh();
    }

    partial void OnSmoothScalingChanged(bool value)
    {
        ScriptedView.FullSizeActors = value;
        if (_settings != null && _settings.SmoothScaling != value)
        {
            _settings.SmoothScaling = value;
            _settings.Save();
        }
        Refresh();
    }

    partial void OnSmoothCameraChanged(bool value)
    {
        Scripted.SmoothCamera = value;
        if (_settings != null && _settings.SmoothCamera != value)
        {
            _settings.SmoothCamera = value;
            _settings.Save();
        }
        Refresh();
    }

    partial void OnSmoothWalkChanged(bool value)
    {
        Scripted.SmoothWalk = value;
        if (_settings != null && _settings.SmoothWalk != value)
        {
            _settings.SmoothWalk = value;
            _settings.Save();
        }
        Refresh();
    }

    partial void OnShowInfoChanged(bool value)
    {
        if (_settings != null && _settings.ShowInfo != value)
        {
            _settings.ShowInfo = value;
            _settings.Save();
        }
    }

    partial void OnRunScriptsChanged(bool value)
    {
        Game.Stop();
        Scripted.Stop();
        Refresh();
    }

    private async Task LoadScriptsAsync(ScummBlock root)
    {
        if (root == null) return;
        try
        {
            await Task.Run(() => Scripted.Load(root, _gameFile));
            ListLanguages();
            Refresh();
        }
        catch (Exception ex) { Log.Warn($"Game scripts: {ex.Message}"); }
    }

    /// <summary>The game being played.</summary>
    public GameState Game { get; } = new();

    /// <summary>What shows it.</summary>
    public GameView View { get; }

    /// <summary>The game, its fonts and its mods loading: done when everything the window shows is in, and <see cref="IsLoaded"/>.</summary>
    public Task Loading { get; }

    /// <summary>The font the game's text is drawn in.</summary>
    public FontChooser Fonts { get; }

    /// <summary>What the game's text is drawn with, or why the chosen font couldn't be used.</summary>
    [ObservableProperty] public partial string FontInfo { get; set; }

    /// <summary>The game as it looks now, for the canvas.</summary>
    [ObservableProperty] public partial GameFrame Frame { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand), nameof(PauseCommand), nameof(StopCommand))]
    public partial bool IsPlaying { get; private set; }

    /// <summary>Whether the scripts' game has booted and not been stopped (playing or paused): Stop ends it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial bool IsStarted { get; private set; }

    /// <summary>Whether the game has the mouse; the window sets it when it captures or lets go.</summary>
    public bool IsMouseCaptured
    {
        get => RunScripts ? Scripted.IsMouseCaptured : Game.IsMouseCaptured;
        set
        {
            if (RunScripts) Scripted.SetMouseCaptured(value);
            else Game.SetMouseCaptured(value);
        }
    }

    [ObservableProperty] public partial string Status { get; private set; }

    /// <summary>The game cursor's position in game units (where the window puts a stray pointer back).</summary>
    public Point CursorPosition => RunScripts
        ? new(Scripted.CursorPosition.X, Scripted.CursorPosition.Y)
        : new(Game.CursorPosition.X, Game.CursorPosition.Y);

    /// <summary>The line drawn over the canvas: what to do next.</summary>
    public string Hint => !IsLoaded ? LoadingText ?? "Loading…"
        : !IsPlaying ? (!RunScripts ? "Press Play to start." : IsStarted ? "Paused: Space or Play carries on, Stop ends the game." : "Press Play or Space to boot the game.")
        // : IsVideoPlaying ? "Esc skips the video."
        : IsMouseCaptured ? null
        // : RunScripts ? "Click to capture the mouse (Ctrl+Alt to release)"
        : "Click to capture the mouse (Ctrl+Alt to release).";

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private void Play()
    {
        if (RunScripts) Scripted.Play();
        else Game.Play();
    }
    private bool CanPlay() => !IsPlaying && IsLoaded;

    /// <summary>Pauses the game where it is (and lets the mouse go); Play carries on.</summary>
    [RelayCommand(CanExecute = nameof(CanPause))]
    private void Pause()
    {
        if (RunScripts) Scripted.Stop();
        else Game.Stop();
    }
    private bool CanPause() => IsPlaying;

    /// <summary>Whether <paramref name="code"/> pauses the scripts' game now (space, unless the scripts turned it off: under water, the F1 menu).</summary>
    public bool IsPauseKey(int code) => RunScripts && IsPlaying && Scripted.IsPauseKey(code);

    /// <summary>A script moved the mouse (<c>cursor put</c>): the window puts the system pointer on <see cref="CursorPosition"/>.</summary>
    public event Action MouseWarped;

    /// <summary>The voice modes, in <see cref="ScriptedGame.VoiceMode"/>'s order, for the Options' list.</summary>
    public string[] VoiceModes { get; } = ["Speech only", "Speech and subtitles", "Subtitles only"];

    public string VoiceModeHelp => "How the lines are given: spoken, spoken with their text, or as text alone (Ctrl+T; the game's own menu sets it too, and keeps it). Once the game is running.";

    /// <summary>How lines are given (<see cref="VoiceModes"/>' index), as the game has it; -1 before it's running.</summary>
    [ObservableProperty] public partial int VoiceMode { get; set; } = -1;

    partial void OnVoiceModeChanged(int value)
    {
        if (value >= 0 && value != Scripted.VoiceMode) Scripted.SetVoiceMode(value);
    }

    /// <summary>Ctrl+T: the next voice mode (speech only, speech and subtitles, subtitles only), said in the toast.</summary>
    public void CycleSubtitles()
    {
        if (!RunScripts) return;
        int mode = Scripted.CycleVoiceMode();
        if (mode >= 0) ShowToast(VoiceModes[mode]);
    }

    /// <summary>Ends the game, as its own Quit does: its state is cleared and Play boots it afresh. The stand-ins just stop.</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (RunScripts) Scripted.Reset();
        else Game.Stop();
    }
    private bool CanStop() => IsPlaying || (RunScripts && IsStarted);

    /// <summary>Moves the game cursor to <paramref name="position"/> (game units).</summary>
    public void MoveCursor(Point position)
    {
        var at = new GamePoint(position.X, position.Y);
        if (RunScripts) Scripted.MoveCursor(at);
        else Game.MoveCursor(at);
    }

    public void PressCursor()
    {
        if (RunScripts) Scripted.Press(Runtime.Scripts.MouseButton.Left);
        else Game.PressCursor();
    }

    public void ReleaseCursor()
    {
        if (RunScripts) Scripted.Release(Runtime.Scripts.MouseButton.Left);
        else Game.ReleaseCursor();
    }

    /// <summary>The right button went down: the scripts see it as their right click; the stand-ins' is global 33.</summary>
    public void RightClick()
    {
        if (RunScripts) Scripted.Press(Runtime.Scripts.MouseButton.Right);
        else Game.RightClick();
    }

    public void ReleaseRight()
    {
        if (RunScripts) Scripted.Release(Runtime.Scripts.MouseButton.Right);
    }

    public void ToggleInventory() => Game.ToggleInventory();

    /// <summary>A short note in the canvas's top right (the quick save's and load's), or null; it goes after a moment.</summary>
    [ObservableProperty] public partial string Toast { get; private set; }

    /// <summary>A system message waiting for a key (the F1 menu's "overwrite this game? (Y/N)"), shown in the middle of the canvas, or null.</summary>
    [ObservableProperty] public partial string SystemMessage { get; private set; }

    private DispatcherTimer _toastTimer;

    private void ShowToast(string text, double seconds = 1.5)
    {
        Toast = text;
        _toastTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Normal, (_, _) =>
        {
            _toastTimer.Stop();
            Toast = null;
        });
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _toastTimer.Start();
    }

    /// <summary>Loads a save file into the running game (the command line's <c>--load</c>), saying so in the toast.</summary>
    public bool LoadSave(string path)
    {
        bool loaded = Scripted.LoadFile(path);
        ShowToast(loaded ? "Loaded" : "Can't load the save");
        return loaded;
    }

    private const int QuickLoadKey = 318, QuickSaveKey = 320; // F4, F6

    /// <summary>
    /// A key, as the engine numbers it (ASCII; F1–F9 are 315–323). The scripts get every key; the stand-ins only
    /// know I. F6 and F4 are the host's quick save and load, which the scripts don't see. Returns whether it was used.
    /// </summary>
    public bool PressKey(int code)
    {
        if (!IsPlaying || code <= 0) return false;
        if (RunScripts)
        {
            if (code == QuickSaveKey) ShowToast(Scripted.QuickSave() ? "Quick Saved" : "Can't quick save now");
            else if (code == QuickLoadKey) ShowToast(Scripted.QuickLoad() ? "Quick Loaded" : Scripted.HasQuickSave ? "Can't quick load now" : "No quick save");
            else Scripted.PressKey(code);
            return true;
        }
        if (code != 'i') return false;
        Game.ToggleInventory();
        return true;
    }

    /// <summary>A key came up; the scripts ask whether keys are held (the cannon's and the ship's Tab and arrows).</summary>
    public void ReleaseKey(int code)
    {
        if (RunScripts && code > 0) Scripted.ReleaseKey(code);
    }

    /// <summary>Every key lets go (the window lost the keyboard).</summary>
    public void ReleaseKeys() => Scripted.ReleaseKeys();

    /// <summary>One jiffy (1/60 s) of game time.</summary>
    public void Tick()
    {
        if (RunScripts) Scripted.Tick();
        else Game.Tick();
    }

    /// <summary>
    /// Runs <paramref name="jiffies"/> jiffies and shows the picture as it is <paramref name="sinceTick"/> of a
    /// jiffy after the last of them: one picture however many ran, and one between ticks while the smooth camera
    /// or sliding actors move it.
    /// </summary>
    public void Advance(int jiffies, double sinceTick)
    {
        _advancing = true;
        try
        {
            for (int i = 0; i < jiffies; i++) Tick();
        }
        finally
        {
            _advancing = false;
        }
        bool moving = RunScripts && Scripted.Present(sinceTick);
        if (_changed || moving)
        {
            _changed = false;
            Refresh();
        }
    }

    private bool _advancing, _changed;

    /// <summary>The game changed: shown now, or once the jiffies being run are done.</summary>
    private void OnChanged()
    {
        if (_advancing) _changed = true;
        else Refresh();
    }

    /// <summary>Debug: actors keep their animation frame while they move and scale (Ctrl+H in the game window).</summary>
    public void ToggleHoldActorFrames()
    {
        ScriptedView.HoldActorFrames = !ScriptedView.HoldActorFrames;
        ShowToast(ScriptedView.HoldActorFrames ? "Actor frames held" : "Actor frames animate");
        Log.Info($"Game: actor frames {(ScriptedView.HoldActorFrames ? "held" : "animate")} (Ctrl+H)");
        Recapture();
    }

    /// <summary>The scales <see cref="CycleHiResMinScale"/> steps through: 0 is hi-res cels at every scale.</summary>
    private static readonly int[] HiResMinScales = [0, 64, 96, 128, 160, 192, 256];

    /// <summary>
    /// Steps the scale below which actors are drawn from their cels in game pixels, not a mod's hi-res cels (Ctrl+R in the game
    /// window, kept in the settings), saying which it is now.
    /// </summary>
    public void CycleHiResMinScale()
    {
        int now = ScriptedView.HiResMinScale, i = Array.IndexOf(HiResMinScales, now);
        int next = HiResMinScales[(i + 1) % HiResMinScales.Length];
        ScriptedView.HiResMinScale = next;
        if (_settings != null)
        {
            _settings.HiResMinScale = next;
            _settings.Save();
        }
        string what = next switch { 0 => "Hi-res actors at every scale", > 255 => "Hi-res actors off", _ => $"Hi-res actors from scale {next} of 255" };
        ShowToast(what);
        Log.Info($"Game: {what} (Ctrl+R)");
        Refresh();
    }

    /// <summary>Switches <see cref="SmoothScaling"/> (Ctrl+U in the game window), saying which it is now.</summary>
    public void ToggleSmoothScaling()
    {
        SmoothScaling = !SmoothScaling;
        ShowToast(SmoothScaling ? "Smooth scaling on" : "Smooth scaling off: actors scaled as the engine does");
        Log.Info($"Game: smooth scaling {(SmoothScaling ? "on" : "off")} (Ctrl+U)");
    }

    /// <summary>Captures the game again (pictures it was waiting for went up to the GPU).</summary>
    public void Recapture()
    {
        if (_advancing) _changed = true;
        else Refresh();
    }

    private void Refresh()
    {
        IsPlaying = RunScripts ? Scripted.IsPlaying : Game.IsPlaying;
        IsStarted = RunScripts && Scripted.IsStarted;
        Status = RunScripts ? Scripted.Status : Game.Status;
        Frame = RunScripts ? ScriptedView.Capture() : View.Capture();
        SystemMessage = RunScripts ? Scripted.SystemMessage : null;
        VoiceMode = RunScripts ? Scripted.VoiceMode : -1; // the game's menu or a loaded save may have changed it
        if (IsVideoPlaying != _wasVideo)
        {
            _wasVideo = IsVideoPlaying;
            OnPropertyChanged(nameof(IsVideoPlaying));
            OnPropertyChanged(nameof(Hint));
        }
        bool captured = IsMouseCaptured;
        if (captured == _wasCaptured) return;
        _wasCaptured = captured;
        OnPropertyChanged(nameof(IsMouseCaptured));
        OnPropertyChanged(nameof(Hint));
    }

    /// <summary>A replaced frame lets go of its cutscene picture (the canvas holds its own while it draws).</summary>
    partial void OnFrameChanged(GameFrame oldValue, GameFrame newValue) => oldValue?.Release();

    private void ApplyFont()
    {
        if (_gameFonts == null) return;
        View.Text = Fonts.CreateRenderer(_gameFonts, subtitles: true, out string info);
        ScriptedView.Text = View.Text;
        FontInfo = info;
    }

    private async Task LoadFontsAsync()
    {
        if (_gameFile == null) return;
        try
        {
            _gameFonts = await Task.Run(() => NutFont.LoadAll(_gameFile));
            ApplyFont();
            Refresh();
        }
        catch (Exception ex) { Log.Warn($"Game window fonts: {ex.Message}"); }
    }
}
