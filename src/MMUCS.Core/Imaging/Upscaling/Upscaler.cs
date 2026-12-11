using System;
using System.IO;
using System.Text.Json.Nodes;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>The ways MMUCS itself can enlarge a picture (<see cref="NeuralUpscaler.BuiltIn"/>).</summary>
public enum UpscaleMethod
{
    /// <summary><see cref="XbrzScaler"/>: pixel art with its edges rounded, scales 2–6.</summary>
    Xbrz,
    /// <summary><see cref="PixelTracer"/>: each colour traced to smooth shapes and drawn at the scale, like a vector drawing.</summary>
    Trace,
}

/// <summary>MMUCS's own scalers (<see cref="Scale"/>), and a hi-res mod's scale.</summary>
public static class Upscaler
{
    /// <summary>
    /// Where the old in-place Icons tool kept a mod's game-size originals (<c>_source/&lt;same path&gt;</c>). Such mods
    /// may still have one: the mods leave it alone, as they leave <c>_unplaced</c>.
    /// </summary>
    public const string SourceFolder = "_source";

    /// <summary>The scale <paramref name="modFolder"/>'s mod.json gives, or null.</summary>
    public static int? ModScale(string modFolder)
    {
        string file = Path.Combine(modFolder, "mod.json");
        if (!File.Exists(file)) return null;
        try { return JsonNode.Parse(File.ReadAllText(file))?["scale"]?.GetValue<int>(); }
        catch (Exception) { return null; }
    }

    /// <summary><paramref name="argb"/> scaled by <paramref name="scale"/> with <paramref name="method"/>.</summary>
    public static uint[] Scale(uint[] argb, int width, int height, UpscaleMethod method, int scale) => method switch
    {
        UpscaleMethod.Xbrz => XbrzScaler.Scale(argb, width, height, scale),
        UpscaleMethod.Trace => PixelTracer.Scale(argb, width, height, scale),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };
}
