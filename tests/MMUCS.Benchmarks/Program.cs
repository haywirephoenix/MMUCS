using MMUCS.Benchmarks;

// Timing and memory checks against the real game, for performance work (see notes/performance.md):
//
//   dotnet run -c Release --project tests/MMUCS.Benchmarks -- <benchmark|all> [path/to/COMI.LA0]
//
// The game comes from the second argument or the MMUCS_GAME environment variable. Run in Release:
// Debug builds time very differently. "all" runs every benchmark except audio (it plays sound)
// and replay (it plays a whole recording; options after the game: --file F, --presents N, --no-smooth, --every S, --seconds S, --collect, --draw, --gpu, --no-uploads, --png FILE, --actor N, --actor-mods-at S, --fast).

var benchmarks = new (string Name, string About, Action Run)[]
{
    ("cutscene", "decoding and converting cutscene frames; frames freed once replaced", Cutscene.Run),
    ("rooms", "what a room switch costs, step by step; single presses and a held key", RoomSwitching.Run),
    ("presses", "how often rooms go black at press speeds from a held key to slow presses", RoomSwitching.RunPressSpeeds),
    ("slow", "single switches on a simulated slow machine: covered after 100 ms, then whole", RoomSwitching.RunSlow),
    ("memory", "room images freed as rooms change, and peak memory", RoomMemory.Run),
    ("library", "room 3 (an image library): opening, lazy icons, toggles over Full-screen objects", RoomMemory.RunLibrary),
    ("tree", "the hierarchy: per-row work, and unfolding a large room with and without colours", Hierarchy.Run),
    ("replay", "a game window recording drawn as the window draws it: frame costs and memory per room", GameReplay.Run),
    ("mods", "the image mods beside the game: reading them, a modded costume's first use, hi-res picture lookups", ModImages.Run),
    ("modplay", "a room played in real time with the image mods: hitches with costume mods read in the step and on workers", ModPlay.Run),
    ("modcodecs", "a room's hi-res sheets as PNG against zstd, LZ4 and QOI: size on disk, decode time, the same pixels", ModCodecs.Run),
    ("modindex", "reading costumes' mod cels (what an actor waits on to be drawn hi-res), step by step", ModIndex.Run),
    ("actortint", "a hi-res actor's tint on the GPU: the tint shader against even tint's flat filter, colours steady and changing", ActorTint.Run),
    ("modpack", "a mod's costume folders packed against their PNGs: reading their cels and hi-res pixels (on a copy)", ModPacking.Run),
    ("audio", "the sound device: reading the play position, clock against real time (plays sound)", Audio.Run),
};

string name = args.Length > 0 ? args[0] : null;
string game = args.Length > 1 ? args[1] : Environment.GetEnvironmentVariable("MMUCS_GAME");
var chosen = name == "all" ? [.. benchmarks.Where(b => b.Name is not ("audio" or "replay" or "actortint" or "mods" or "modplay" or "modcodecs" or "modpack" or "modindex"))] : benchmarks.Where(b => b.Name == name).ToArray();
if (chosen.Length == 0 || string.IsNullOrEmpty(game) || !File.Exists(game))
{
    Console.WriteLine("usage: MMUCS.Benchmarks <benchmark|all> [path/to/COMI.LA0]   (or set MMUCS_GAME)");
    foreach (var (Name, About, Run) in benchmarks) Console.WriteLine($"  {Name,-9} {About}");
    return string.IsNullOrEmpty(name) ? 0 : 1;
}

Host.GameFile = game;
foreach (var (Name, About, Run) in chosen)
{
    Console.WriteLine($"── {Name}: {About}");
    Run();
    Console.WriteLine();
}
return 0;
