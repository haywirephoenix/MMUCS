using MMUCS.Core.Audio;
using MMUCS.Core.Media;
using MMUCS.Runtime.Sound;
using Xunit;

namespace MMUCS.Runtime.Tests;

/// <summary>
/// Music mods: a replacement track is built as an iMUS sound the game's player loops like its own, and the
/// mods beside the game decode to the MD5 their FLAC streams carry.
/// </summary>
public class MusicModTests
{
    private static string Game => Environment.GetEnvironmentVariable("MMUCS_GAME") is { } g && File.Exists(g) ? g : null;

    [Fact]
    public void BuiltTrackPlaysItsIntroThenLoopsAndMarksTheLoopsEnd()
    {
        // Ten frames counting up: an intro of 2, a loop of 2..8, a tail of 8..10 for the crossfade.
        var sound = ImusSound.Build(100, 1, 10,
            [new(0, 2), new(2, 6), new(8, 2)], [new(8, 2, 0, 0)], [new(0, "title"), new(8, "_end")], 10,
            (bytes, at) => { for (int i = 0; i < 10; i++) bytes[at + i * 2 + 1] = (byte)i; });
        Assert.Equal("title", sound.Title);
        Assert.Equal(10, sound.FrameCount);

        var player = new ImusPlayer(sound);
        var markers = new List<string>();
        player.EventRaised += e => { if (e.Kind == ImusEvent.EventKind.Marker) markers.Add(e.Text); };
        var buffer = new float[16];
        Assert.Equal(16, player.Read(buffer));
        int[] heard = [.. buffer.Select(s => (int)Math.Round(s * 128))];
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 2, 3, 4, 5, 6, 7, 2, 3], heard);
        Assert.Equal(["title", "_end", "_end"], markers);
    }

    [Fact]
    public void MusicSaysWhichFileStandsInForTheGamesTrack()
    {
        var sound = ImusSound.Build(100, 1, 4, [new(0, 4)], [], [], 4, (_, _) => { }, "/mods/music/Album/01 - Theme.flac");
        var music = new MixerMusic(_ => sound);
        music.Start(new MusicCue(2, 1099, "stateMenu", 0, 0, 0, "1099-Menu"), 0);
        Assert.Null(music.Replacement); // still loading
        SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded; }, 5000);
        Assert.Equal("/mods/music/Album/01 - Theme.flac", music.Replacement);

        var own = ImusSound.Build(100, 1, 4, [new(0, 4)], [], [], 4, (_, _) => { });
        var game = new MixerMusic(_ => own);
        game.Start(new MusicCue(2, 1099, "stateMenu", 0, 0, 0, "1099-Menu"), 0);
        SpinWait.SpinUntil(() => { game.Update(); return game.IsLoaded; }, 5000);
        Assert.Null(game.Replacement);
    }

    [Fact]
    public void AModsTrackThatRunsOutGivesWayASecondEarlyAndTheNextCrossfadesOverIt()
    {
        // 4 s at 100 Hz, loud throughout; the state's track after it is silent, so what's heard is the mod's.
        ImusSound Track(string source, byte level) => ImusSound.Build(100, 1, 400, [new(0, 400)], [], [], 400,
            (bytes, at) => { for (int i = 0; i < 400; i++) bytes[at + i * 2 + 1] = level; }, source);
        var sequence = new MusicCue(2, 2420, "seqEruption", 0, 0, 0, "2420-Eruption");
        var state = new MusicCue(2, 1570, "stateVolcano", 0, 0, 0, "1570-Volcano");
        foreach (bool mod in new[] { true, false })
        {
            var mixer = new Mixer(100);
            var music = new MixerMusic(c => c == sequence ? Track(mod ? "/mods/music/53 - Lemonhead's Domain.flac" : null, 64) : Track(null, 0)) { Mixer = mixer };
            music.Start(sequence, 0);
            SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded; }, 5000);
            var block = new float[20]; // 10 frames
            int frames = 0;
            while (music.Playing != 0 && frames < 500)
            {
                mixer.Read(block);
                frames += 10;
            }
            // The game's own track plays to its end; a mod's counts as over with a second of it left (the player reads a little ahead of the mix).
            Assert.InRange(frames, mod ? 250 : 350, mod ? 310 : 410);
            if (!mod) continue;

            music.Start(state, 0);
            Assert.Equal(state.SoundId, music.Playing);
            SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded; }, 5000);
            Assert.Equal(state, music.Current);
            mixer.Read(block);
            Assert.Contains(block, s => s > 0.1f); // the mod's track fades out under the state's, not cut
        }
    }

    [Fact]
    public void SwitchingModsOffReloadsThePlayingTrackAsTheGamesAndAReloadOfTheSameSoundCarriesOn()
    {
        var mod = ImusSound.Build(100, 1, 400, [new(0, 400)], [], [], 400, (_, _) => { }, "/mods/music/Album/01 - Theme.flac");
        var own = ImusSound.Build(100, 1, 400, [new(0, 400)], [], [], 400, (_, _) => { });
        bool mods = true;
        var music = new MixerMusic(_ => mods ? mod : own); // no mixer: the track doesn't move on by itself
        var cue = new MusicCue(2, 1099, "stateMenu", 0, 0, 0, "1099-Menu");
        music.Resume(new MusicPlace(cue, 0, 44));
        SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded; }, 5000);
        Assert.Equal(44, music.Place?.Frame);

        // The loader gives the same sound: the track carries on where it was.
        music.Reload();
        SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded && music.Place?.Frame == 44; }, 5000);
        Assert.Equal("/mods/music/Album/01 - Theme.flac", music.Replacement);
        Assert.Equal(44, music.Place?.Frame);

        // Mods off: the game's own track takes over, from its start.
        mods = false;
        music.Reload();
        SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded && music.Replacement == null; }, 5000);
        Assert.Null(music.Replacement);
        Assert.Equal(new MusicPlace(cue, 0, 0), music.Place);
    }

    [Fact]
    public void AHookTheModsTrackHasNoJumpForIsPlayedByTheGamesTrackFromWhereItsJumpsGo()
    {
        // The game's track loops 0..300 and leaves for its sting at 300 on hook 1; the mod's only loops.
        var mod = ImusSound.Build(100, 1, 400, [new(0, 400)], [new(400, 0, 0, 500)], [], 400, (_, _) => { }, "/mods/music/Album/35 - Sea.flac");
        var own = ImusSound.Build(100, 1, 400, [new(0, 300), new(300, 100)], [new(100, 300, 1, 300), new(200, 300, 1, 300), new(300, 0, 0, 500)],
            [new(300, "end"), new(380, "_end")], 400, (_, _) => { });
        var music = new MixerMusic(_ => mod) { Own = _ => own }; // no mixer: the track doesn't move on by itself
        var cue = new MusicCue(3, 2275, "seqMonkeys", 0, 0, 60, "2275-Monkeys");
        music.Start(cue, 0);
        SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded; }, 5000);
        Assert.Equal("/mods/music/Album/35 - Sea.flac", music.Replacement);

        music.SetHook(1); // seqAttack
        SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded && music.Replacement == null; }, 5000);
        Assert.Null(music.Replacement);
        Assert.Equal(new MusicPlace(cue, 0, 300), music.Place);
        Assert.Equal(2275, music.Playing);

        // A hook the game's track has no jump for either: the mod's carries on.
        var plain = new MixerMusic(_ => mod) { Own = _ => ImusSound.Build(100, 1, 400, [new(0, 400)], [], [], 400, (_, _) => { }) };
        plain.Start(cue, 0);
        SpinWait.SpinUntil(() => { plain.Update(); return plain.IsLoaded; }, 5000);
        plain.SetHook(2);
        SpinWait.SpinUntil(() => { plain.Update(); return plain.IsLoaded; }, 5000);
        Thread.Sleep(50);
        plain.Update();
        Assert.Equal("/mods/music/Album/35 - Sea.flac", plain.Replacement);
    }

    [Fact]
    public void AModsTrackSwitchedToWithAHookIsPlayedByTheGamesTrackFromWhereItsJumpsGo()
    {
        // The song's verses: seqVerse2 switches to the same track with hook 2, and the game's jumps from its
        // start to verse 2 (2311-Song: frame 358 → "start2"). The mod's track only plays the first verse.
        var mod = ImusSound.Build(100, 1, 400, [new(0, 400)], [new(400, 0, 0, 500)], [], 400, (_, _) => { }, "/mods/music/Album/41 - Song.flac");
        var own = ImusSound.Build(100, 1, 400, [new(0, 200), new(200, 200)], [new(10, 200, 2, 0), new(400, 200, 0, 0)], [], 400, (_, _) => { });
        var music = new MixerMusic(_ => mod) { Own = _ => own };
        var verse1 = new MusicCue(3, 2311, "seqVerse1", 0, 0, 60, "2311-Song");
        var verse2 = new MusicCue(2, 2312, "seqVerse2", 0, 2, 60, "2311-Song");
        music.Start(verse1, 0);
        SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded; }, 5000);
        Assert.Equal("/mods/music/Album/41 - Song.flac", music.Replacement);

        music.Switch(verse2, 1000, samePlace: false, 2);
        SpinWait.SpinUntil(() => { music.Update(); return music.IsLoaded && music.Current == verse2; }, 5000);
        Assert.Null(music.Replacement);
        Assert.Equal(new MusicPlace(verse2, 2, 200), music.Place);

        // A hook the game's track has no jump for: the mod's track plays it, from its start.
        var verse9 = new MusicCue(2, 2319, "seqSongEnd", 0, 9, 60, "2311-Song");
        var plain = new MixerMusic(_ => mod) { Own = _ => own };
        plain.Start(verse1, 0);
        SpinWait.SpinUntil(() => { plain.Update(); return plain.IsLoaded; }, 5000);
        plain.Switch(verse9, 1000, samePlace: false, 9);
        SpinWait.SpinUntil(() => { plain.Update(); return plain.IsLoaded && plain.Current == verse9; }, 5000);
        Assert.Equal("/mods/music/Album/41 - Song.flac", plain.Replacement);
        Assert.Equal(new MusicPlace(verse9, 9, 0), plain.Place);
    }

    [Fact]
    public void BlankEntriesAreLeftToTheGameOtherFieldsAreIgnoredAndFilesAreFoundUnderMusic()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-mods-" + Guid.NewGuid().ToString("N"));
        string mod = Path.Combine(dir, "_mods", "Album");
        Directory.CreateDirectory(Path.Combine(mod, "music", "Disc 1"));
        try
        {
            File.WriteAllBytes(Path.Combine(mod, "music", "Disc 1", "01 - Theme.flac"), []);
            File.WriteAllText(Path.Combine(mod, "mod.json"), """
                { "tracks": {
                    "1099-Menu": { "file": "01 - Theme.flac", "start": "0:01.5", "score": 0.97, "notes": ["a note"] },
                    "1100-Hold1": { "file": "", "score": 0.12, "best": "02 - Other.flac" },
                    "1101-Hold2": "",
                    "1102-Hold3": "03 - Not Added Yet.flac",
                    "opening.san start": "01 - Theme.flac"
                } }
                """);
            // A mod with no tracks (object images only) isn't a music mod.
            Directory.CreateDirectory(Path.Combine(dir, "_mods", "Wide"));
            File.WriteAllText(Path.Combine(dir, "_mods", "Wide", "mod.json"), """{ "enabled": true }""");
            var mods = MusicMods.Load(Path.Combine(dir, "COMI.LA0"));
            Assert.Empty(mods.Problems);
            // A file the player hasn't added is missing, not a problem: the game's own track plays.
            Assert.Equal(["Album: 1102-Hold3: 03 - Not Added Yet.flac"], mods.Missing);
            Assert.DoesNotContain(1102, mods.Tracks.Keys);
            Assert.Equal(["Album"], mods.Mods);
            Assert.Equal([1099], mods.Tracks.Keys);
            Assert.Equal(1.5, mods.Tracks[1099].Start);
            // The file is found by its name in a folder under music/.
            Assert.Equal(Path.Combine(mod, "music", "Disc 1", "01 - Theme.flac"), mods.Tracks[1099].File);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void OnlyAHookZeroJumpBackIsALoop()
    {
        static ImusSound With(params ImusSound.Jump[] jumps) => ImusSound.Build(100, 1, 10, [new(0, 2), new(2, 8)], jumps, [], 10, (_, _) => { });
        Assert.False(With().LoopsBack);
        Assert.False(With(new ImusSound.Jump(0, 2, 0, 500)).LoopsBack); // past the lead-in
        Assert.False(With(new ImusSound.Jump(8, 2, 3, 500)).LoopsBack); // back, on a hook the scripts pick
        Assert.True(With(new ImusSound.Jump(0, 2, 0, 500), new ImusSound.Jump(8, 2, 0, 500)).LoopsBack);
    }

    [Fact]
    public void ModTrackLoopsOnlyWhereTheGamesOwnDoes()
    {
        if (Game == null || MusicTable.Load(Game) is not { } table) return;
        var mods = MusicMods.Load(Game);
        var load = MixerMusic.WithMods(Game, MixerMusic.FromBundles(Game));
        // 2105-Interlude1 ends by running out, and the scripts' room music waits for that; 1100-Hold1 loops.
        // 2420-Eruption and 2445-Skull Arrive jump only past their lead-ins, and run out as the scripts' sequences end.
        foreach (var (number, loops) in new[] { (2105, false), (1100, true), (2420, false), (2445, false) })
        {
            if (!mods.Tracks.TryGetValue(number, out var track) || track.Loop != null) continue;
            var cue = table.States.Concat(table.Sequences).First(c => c.FileNumber == number);
            var sound = load(cue);
            Assert.NotNull(sound.Source);
            Assert.Equal(loops, sound.Jumps.Count > 0);
        }
    }

    [Fact]
    public void ModsBesideTheGameDecodeToTheirMd5()
    {
        if (Game == null || MusicMods.Folder(Game) is not { } folder || !Directory.Exists(folder)) return;
        var mods = MusicMods.Load(Game);
        Assert.Empty(mods.Problems);
        // Files the player hasn't added (mods.Missing) are left to the game; the ones there must decode.
        Assert.All(mods.Tracks.Values, t => Assert.True(File.Exists(t.File), t.File));
        foreach (var file in mods.Tracks.Values.Select(t => t.File).Distinct().Take(3))
            Assert.True(Flac.Open(file).Verify(), file);
        if (mods.Tracks.Values.FirstOrDefault() is { } track)
        {
            var sound = MusicMods.Build(track);
            Assert.Contains(sound.Markers, m => m.Text == "_end");
            Assert.True(sound.FrameCount > 0);
        }
    }

    [Fact]
    public void AModsTrackDecodesTheSameFromAnywhereInItWholeOrInParts()
    {
        if (Game == null || MusicMods.Folder(Game) is not { } folder || !Directory.Exists(folder)) return;
        // The longest file: decoded whole, it's done in parts at once; a short stretch is one part from the frame holding its start.
        var file = MusicMods.Load(Game).Tracks.Values.Select(t => t.File).Where(File.Exists).Distinct().MaxBy(f => new FileInfo(f).Length);
        if (file == null) return;
        var flac = Flac.Open(file);
        var memory = Flac.Parse(File.ReadAllBytes(file));
        int bpf = flac.Channels * 2;
        long total = flac.TotalFrames;
        var whole = new byte[total * bpf];
        Assert.Equal(total, flac.Decode16(0, total, whole));
        foreach (long first in new[] { 0L, 1, 4095, 4096, 4097, total / 3, total / 2 + 12345, total - 5000 })
        {
            long count = Math.Min(20000, total - first);
            var expected = whole.AsSpan((int)(first * bpf), (int)(count * bpf));
            foreach (var source in new[] { flac, memory })
            {
                var part = new byte[count * bpf + 3];
                Assert.Equal(count, source.Decode16(first, count, part, 3));
                Assert.True(part.AsSpan(3).SequenceEqual(expected), $"{Path.GetFileName(file)} from {first}");
            }
        }
        // Past the end: only what's there.
        Assert.Equal(100, flac.Decode16(total - 100, 1000, new byte[1000 * bpf]));
    }

    [Fact]
    public void AModsTrackStreamedReadsWhatDecodingItWholeGives()
    {
        if (Game == null || MusicMods.Folder(Game) is not { } folder || !Directory.Exists(folder)) return;
        var file = MusicMods.Load(Game).Tracks.Values.Select(t => t.File).Where(File.Exists).Distinct().MaxBy(f => new FileInfo(f).Length);
        if (file == null) return;
        var flac = Flac.Open(file);
        int ch = flac.Channels;
        long first = flac.TotalFrames / 3, length = Math.Min(flac.TotalFrames - first, 10 * StreamedSamples.ChunkFrames + 1234);
        var whole = new byte[length * ch * 2];
        Assert.Equal(length, flac.Decode16(first, length, whole));
        var expected = new float[length * ch];
        Pcm.ToFloat(whole, 16, 0, expected, expected.Length);

        var streamed = new StreamedSamples(Flac.Open(file), first, length, [(length - 5000, 1000)]);
        // In order, in reads that cross chunks.
        var got = new float[length * ch];
        for (long f = 0; f < length; f += 1000)
        {
            int n = (int)Math.Min(1000, length - f);
            streamed.Read(f, got.AsSpan((int)(f * ch), n * ch), n);
        }
        Assert.True(got.AsSpan().SequenceEqual(expected));
        // Anywhere, as after a seek or a jump.
        foreach (long f in new[] { 1000L, length / 2, 5, StreamedSamples.ChunkFrames - 7, length - 300 })
        {
            var part = new float[300 * ch];
            streamed.Read(f, part, 300);
            Assert.True(part.AsSpan().SequenceEqual(expected.AsSpan((int)(f * ch), 300 * ch)), $"from {f}");
        }
        // Past the end, silence.
        var tail = new float[20 * ch];
        Array.Fill(tail, 1f);
        streamed.Read(length - 10, tail, 20);
        Assert.True(tail.AsSpan(0, 10 * ch).SequenceEqual(expected.AsSpan((int)((length - 10) * ch))));
        Assert.All(tail[(10 * ch)..], v => Assert.Equal(0f, v));
    }
}
