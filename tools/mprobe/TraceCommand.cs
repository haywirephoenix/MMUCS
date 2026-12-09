using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using MMUCS.Core;
using MMUCS.Core.Imaging;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Imaging.Vector;
using MMUCS.Core.Scumm;
using MMUCS.Player.Rooms;
using SkiaSharp;

/// <summary>
/// <c>mprobe trace COSTUME [ANIM…] [--cels N,N…] [--merge N] [--clip] [--no-thin-shadow] [--supersample] [--ink] [--ink-dark 0-1] [--ink-join PX] [--ink-smooth PX] [--ink-by-width] [--ink-widest PX] [--clean-up PX] [--corner-angle DEG] [--absorb] [--absorb-area PX²] [--absorb-mix LEVELS] [--detail-size PX] [--detail-keep 0-1] [--outline] [--outline-width PX] [--line-art] [--line-width PX] [--tracer mmucs|vtracer] [--vt-mode spline|polygon|pixel] [--vt-speckle PX] [--vt-simplify PX] [--widths] [--render DIR] [--from xbrz|trace|coverage|depixel|nearest|esrgan|cugan|waifu2x|onnx|MOD] [--model NAME] [--prepass nearest|soft|xbrz|trace|coverage|depixel[:N]] [--pin] [--pin-size PX] [--flat|--bleed] [--tolerance PX] [--contour] [--smooth PX] [--blend LEVELS] [--ramp-width N] [--cached] [--out MOD] [--scale N] [--png] [--svg-only] [--bench]</c>:
/// traces a costume's game cels
/// into SVG cels (<see cref="CelTracer"/>, the subset <see cref="SvgCel"/> reads), their fills naming the costume's colours.
/// With ANIM, only the cels those animations draw (every direction); with <c>--cels</c>, those; else every cel. Prints each
/// cel's SVG size and how it comes back down to game pixels (the pixels that differ from the game's), and the totals beside
/// the same cels traced to <c>--scale</c>× PNGs (<see cref="PixelTracer"/>, what an upscaled-cel mod would ship), raw and
/// deflated. "Outline drift" is how far the curves sit from the pixels' edges on average (the area between them over the
/// edges' length, at 8 samples a pixel): a steady figure across a walk's frames means the outlines are traced alike.
/// <c>--out MOD</c> writes MOD/rooms/&lt;room&gt;/costumes/akos_&lt;offset&gt;/cel_NNN.svg (and mod.json's "scale"),
/// <c>--png</c> the traced PNGs beside them as cel_NNN.png (which the game would draw instead), and <c>--bench</c> times
/// drawing each SVG and its PNG with Skia on the CPU at a few sizes. <c>--merge N</c> and <c>--clip</c> are
/// <see cref="CelTracer.Options"/> (patches of N pixels or fewer merged into their neighbours first; the silhouette traced
/// alone and the colours clipped to it); <c>--no-thin-shadow</c> leaves out the shadow no wider than a game pixel (the
/// soft-edge ring round a cel, <see cref="CelTracer.DropThinShadow"/>); <c>--supersample</c> reads an upscaled picture at
/// twice its size, so thin lines aren't broken (<see cref="CelTracer.Options.Supersample"/>); <c>--ink</c> redraws the ink
/// (colours no brighter than <c>--ink-dark</c>, 0.5) as pen strokes, ends within <c>--ink-join</c> game pixels joined (2)
/// and each line kept within <c>--ink-smooth</c> of the ink's middle (0.3; <see cref="InkLines"/>); <c>--svg-only</c> leaves out the PNGs (the slow part) and their sizes.
/// <c>--from</c> traces an upscaled picture of each cel instead of its game pixels (<see cref="CelTracer.TraceUpscaled"/>):
/// <c>xbrz</c> or <c>trace</c> make it with MMUCS's own upscalers (<c>nearest</c>, each pixel repeated, is the control), and a hi-res mod folder (ESRGAN's output dropped into
/// the costume export's layout, say) gives its cel_NNN.png, at that mod's scale; <c>esrgan</c> runs Real-ESRGAN
/// (<see cref="NeuralUpscaler.Esrgan"/>, installed from the Modding Tools or on the PATH) on every cel at once, with <c>--model</c>
/// (realesrgan-x4plus-anime by default), and <c>cugan</c> Real-CUGAN (<see cref="NeuralUpscaler.Cugan"/>; its models are a
/// set and a denoise level, "se conservative" by default, "pro no-denoise" and so on). The PNG column is then that picture. The costume's side is <see cref="CostumeTracing"/>.
/// <c>--smooth PX</c> smooths every fill's edges that far (game pixels) before fitting (<see cref="CelTracer.Options.Smooth"/>);
/// <c>--blend LEVELS</c> and <c>--ramp-width N</c> are the coverage settings for game pixels (10 and 5).
/// <c>--contour</c> traces sub-pixel edges (<see cref="CelTracer.Options.Contour"/>: boundaries moved to where the anti-aliasing puts them).
/// <c>--cached</c> traces as the SVG cels tool does, through <see cref="TraceCache"/> (a trace or its fills done before are reused).
/// <c>--line-art</c> traces the dark lines from the game's pixels as centrelines at one width (<see cref="LineArt"/>,
/// <c>--line-width PX</c> or as measured), the colours meeting under them; <c>--widths</c> measures the lines' widths as drawn
/// (<see cref="CostumeTracing.LineWidths(SvgCel, MMUCS.Core.Scumm.IndexedSurface, CelTracer.Options)"/>) and frame to frame; <c>--render DIR</c>
/// writes each cel's pixels beside its SVG drawn by Skia. <c>sil px</c> is the pixels that come back in or out of the silhouette.
/// <c>--tolerance PX</c> is <see cref="CelTracer.Options.Tolerance"/>: how far a fitted side may stray, in the traced
/// picture's pixels (0.5; with <c>--from</c> at 4×, 1–2 smooths over an upscaler's small steps).
/// </summary>
internal static class TraceCommand
{
    public static int Run(ScummBlock root, List<string> a, Func<List<string>, string, string> takeOption)
    {
        string celsText = takeOption(a, "--cels"), outDir = takeOption(a, "--out"), scaleText = takeOption(a, "--scale");
        string mergeText = takeOption(a, "--merge"), fromText = takeOption(a, "--from"), toleranceText = takeOption(a, "--tolerance");
        string modelText = takeOption(a, "--model"), prepassText = takeOption(a, "--prepass"), pinText = takeOption(a, "--pin-size");
        bool pin = a.Remove("--pin") | pinText != null;
        bool? flat = a.Remove("--flat") ? true : a.Remove("--bleed") ? false : null;
        string smoothText = takeOption(a, "--smooth"), blendText = takeOption(a, "--blend"), rampText = takeOption(a, "--ramp-width");
        string inkDarkText = takeOption(a, "--ink-dark"), inkJoinText = takeOption(a, "--ink-join"), inkSmoothText = takeOption(a, "--ink-smooth");
        string inkWidestText = takeOption(a, "--ink-widest");
        string cleanText = takeOption(a, "--clean-up"), cornerText = takeOption(a, "--corner-angle");
        string absorbAreaText = takeOption(a, "--absorb-area"), absorbMixText = takeOption(a, "--absorb-mix");
        bool absorb = a.Remove("--absorb") | absorbAreaText != null | absorbMixText != null;
        string detailSizeText = takeOption(a, "--detail-size"), detailKeepText = takeOption(a, "--detail-keep");
        string outlineWidthText = takeOption(a, "--outline-width");
        bool outline = a.Remove("--outline") | outlineWidthText != null;
        string lineWidthText = takeOption(a, "--line-width"), renderDir = takeOption(a, "--render");
        string tracerText = takeOption(a, "--tracer"), vtModeText = takeOption(a, "--vt-mode");
        string vtSpeckleText = takeOption(a, "--vt-speckle"), vtSimplifyText = takeOption(a, "--vt-simplify");
        bool lineArt = a.Remove("--line-art") | lineWidthText != null, widths = a.Remove("--widths") | lineArt;
        bool inkByWidth = a.Remove("--ink-by-width");
        bool ink = a.Remove("--ink") | inkDarkText != null | inkJoinText != null | inkSmoothText != null | inkWidestText != null | inkByWidth;
        double Number(string text, string name, double fallback) => text == null ? fallback
            : double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v >= 0 ? v
            : throw new UsageException($"{name} {text}: a number, 0 or over");
        bool writePng = a.Remove("--png"), bench = a.Remove("--bench"), clip = a.Remove("--clip"), svgOnly = a.Remove("--svg-only");
        bool dropThinShadow = a.Remove("--no-thin-shadow"), supersample = a.Remove("--supersample"), useCache = a.Remove("--cached"), contour = a.Remove("--contour");
        int merge = mergeText == null ? 0 : int.TryParse(mergeText, out int mg) && mg > 0 ? mg : throw new UsageException($"--merge {mergeText}: a number of pixels over 0");
        double tolerance = toleranceText == null ? CelTracer.Tolerance
            : double.TryParse(toleranceText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double tl) && tl > 0 ? tl
            : throw new UsageException($"--tolerance {toleranceText}: pixels over 0");
        var defaults = new CelTracer.Options();
        var options = new CelTracer.Options(merge, clip, tolerance, dropThinShadow, supersample, ink,
            Number(inkDarkText, "--ink-dark", defaults.InkDarkness), Number(inkJoinText, "--ink-join", defaults.InkJoin), Number(inkSmoothText, "--ink-smooth", defaults.InkSmooth), contour,
            Number(smoothText, "--smooth", 0), Number(blendText, "--blend", defaults.Blend), (int)Number(rampText, "--ramp-width", defaults.RampWidth),
            inkByWidth, Number(inkWidestText, "--ink-widest", defaults.InkWidest),
            Number(cleanText, "--clean-up", 0), Number(cornerText, "--corner-angle", defaults.CornerAngle),
            absorb, Number(absorbAreaText, "--absorb-area", defaults.AbsorbArea), Number(absorbMixText, "--absorb-mix", defaults.AbsorbMix),
            Number(detailSizeText, "--detail-size", defaults.DetailSize), Number(detailKeepText, "--detail-keep", defaults.DetailKeep),
            outline, Number(outlineWidthText, "--outline-width", 0),
            pin, pinText == null ? 1 : int.TryParse(pinText, out int ps) && ps >= 1 ? ps : throw new UsageException($"--pin-size {pinText}: a number of game pixels, 1 or over"),
            lineArt, Number(lineWidthText, "--line-width", 0));
        // Any of VTracer's own settings picks it.
        tracerText ??= vtModeText != null || vtSpeckleText != null || vtSimplifyText != null ? "vtracer" : null;
        if (tracerText?.ToLowerInvariant() is { } tracer)
        {
            if (tracer == "vtracer")
            {
                string vt = VTracer.Find() ?? throw new UsageException($"--tracer vtracer: no {VTracer.ProgramName} in {VTracer.InstallFolder} or on the PATH (install it from the Modding Tools' SVG cels)");
                string mode = vtModeText ?? "spline";
                if (!VTracer.Modes.Contains(mode)) throw new UsageException($"--vt-mode {mode}: {string.Join(", ", VTracer.Modes)}");
                options = options with
                {
                    Tracer = TracerEngine.VTracer, VtProgram = vt, VtMode = mode,
                    VtSpeckle = (int)Number(vtSpeckleText, "--vt-speckle", defaults.VtSpeckle), VtSimplify = Number(vtSimplifyText, "--vt-simplify", 0),
                };
            }
            else if (tracer != "mmucs") throw new UsageException($"--tracer {tracerText}: mmucs or vtracer");
        }
        var from = fromText?.ToLowerInvariant() switch
        {
            null => CelSource.Game,
            "nearest" => CelSource.Nearest,
            "xbrz" => CelSource.Xbrz,
            "trace" => CelSource.PixelTracer,
            "coverage" => CelSource.Coverage,
            "depixel" => CelSource.Depixelize,
            "esrgan" => CelSource.Esrgan,
            "cugan" => CelSource.Cugan,
            "waifu2x" => CelSource.Waifu2x,
            "onnx" => CelSource.Onnx,
            _ => Directory.Exists(fromText) ? CelSource.Mod : throw new UsageException($"--from {fromText}: xbrz, trace, coverage, depixel, nearest, esrgan, cugan, waifu2x, onnx, or a hi-res mod's folder"),
        };
        if (from == CelSource.Mod && scaleText == null) scaleText = (Upscaler.ModScale(fromText) ?? 0).ToString();
        if (svgOnly && writePng) throw new UsageException("--png needs the PNGs --svg-only leaves out");
        int scale = scaleText == null ? 4 : int.TryParse(scaleText, out int s) && s > 1 ? s : throw new UsageException($"--scale {scaleText}: a whole number over 1");
        string esrgan = null;
        var neural = CostumeTracing.NeuralOf(from);
        if (neural != null)
        {
            esrgan = neural.Find() ?? throw new UsageException($"--from {fromText}: no {neural.ProgramName} in {neural.InstallFolder} or on the PATH (install it from the Modding Tools' SVG cels)");
            modelText ??= from switch { CelSource.Cugan => "se conservative", CelSource.Waifu2x => "cunet denoise1x", CelSource.Onnx => "4xHFA2k_ludvae_realplksr_dysample", _ => "realesrgan-x4plus-anime" };
            if (!neural.Models(esrgan).Any(m => m.Name == modelText))
                throw new UsageException($"--model {modelText}: {neural.Title} has {string.Join(", ", neural.Models(esrgan))}");
        }
        Prepass prepass;
        try { prepass = Prepass.Parse(prepassText); }
        catch (ArgumentException ex) { throw new UsageException($"--prepass {prepassText}: {ex.Message}"); }
        if (prepass != null && neural == null) throw new UsageException("--prepass enlarges a cel before a neural upscaler: use it with --from esrgan, cugan, waifu2x or onnx");
        var positional = a.Where(x => !x.StartsWith("--")).ToList();
        if (positional.Count < 2 || !int.TryParse(positional[1], out int number)) throw new UsageException(Usage);
        var costume = CostumeTracing.Open(root, number) ?? throw new UsageException($"no costume {number}");
        string folder = costume.Folder ?? throw new UsageException($"costume {number} is in no room, so has no mod folder");

        var cels = new SortedSet<int>();
        if (celsText != null)
            foreach (var part in celsText.Split(',', StringSplitOptions.RemoveEmptyEntries))
                cels.Add(int.TryParse(part, out int n) ? n : throw new UsageException($"--cels {part}: a cel number"));
        foreach (var anim in positional.Skip(2))
            cels.UnionWith(costume.AnimCels(int.TryParse(anim, out int n) ? n : throw new UsageException($"{anim} isn't an animation number")));
        if (cels.Count == 0) cels.UnionWith(Enumerable.Range(0, costume.CelCount));

        // A neural upscaler does every cel in one go: it loads its model each run.
        Dictionary<int, uint[]> upscaled = null;
        if (esrgan != null)
        {
            var list = cels.Select(c => (Cel: c, Surface: costume.Cel(c, options))).Where(c => c.Surface != null).ToList();
            Console.WriteLine($"upscaling {list.Count} cels with {neural.Title} ({modelText}, ×{scale}{(prepass != null ? $", after {prepass}" : "")})…");
            var sw = Stopwatch.StartNew();
            var pictures = costume.UpscaleWith(neural, esrgan, [.. list.Select(c => c.Surface)], modelText, scale, default, prepass, flat);
            upscaled = list.Select((c, i) => (c.Cel, pictures[i])).ToDictionary(x => x.Cel, x => x.Item2);
            Console.WriteLine($"upscaled in {sw.Elapsed.TotalSeconds:0.0} s");
        }

        string dir = outDir == null ? null : Path.Combine(outDir, folder);
        if (dir != null)
        {
            Directory.CreateDirectory(dir);
            if (!File.Exists(Path.Combine(outDir, "mod.json")))
                File.WriteAllText(Path.Combine(outDir, "mod.json"),
                    System.Text.Json.JsonSerializer.Serialize(new { enabled = true, name = Path.GetFileName(Path.GetFullPath(outDir).TrimEnd('/')), scale }, GameMods.JsonText) + "\n");
            else GameMods.SetScale(outDir, scale);
        }

        string fromName = from switch { CelSource.Game => "", CelSource.Esrgan or CelSource.Cugan or CelSource.Waifu2x or CelSource.Onnx => $", from {neural.Title} {modelText} at {scale}×", _ => $", from {fromText} at {scale}×" };
        Console.WriteLine($"costume {number} ({folder.Replace('\\', '/')}): {cels.Count} cels, traced to SVG ({options}{fromName}){(svgOnly ? "" : $" and to {scale}× PNG")}");
        Console.WriteLine($"{"cel",-8}{"size",9}{"paths",6}{"svg B",8}{"png B",9}{"off px",8}{"sil px",7}{"drift",7}{"trace ms",9}{(widths ? $"{"width",7}{"w iqr",7}{"w 10-90",8}{"game w",8}{"g iqr",7}{"g 10-90",8}" : "")}");
        var celWidths = new List<double>();
        var allWidths = new List<double>();
        var gameWidths = new List<double>();
        long svgBytes = 0, pngBytes = 0, svgDeflated = 0, pngDeflated = 0, svgAll = 0, pngAll = 0;
        int traced = 0, off = 0, opaque = 0, silhouetteOff = 0;
        var drifts = new List<double>();
        var traceTime = new Stopwatch();
        var benchCels = new List<(int Cel, SvgCel Svg, uint[] Png, int W, int H)>();
        using var svgZip = new MemoryStream();
        using var pngZip = new MemoryStream();
        using (var svgDeflate = new DeflateStream(svgZip, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var pngDeflate = new DeflateStream(pngZip, CompressionLevel.SmallestSize, leaveOpen: true))
            foreach (int cel in cels)
            {
                var surface = costume.Cel(cel, options);
                if (surface == null) continue;
                traceTime.Restart();
                var argb = costume.Argb(surface);
                int bw = surface.Width * scale, bh = surface.Height * scale;
                uint[] source = null;
                byte[] sourcePng = null;
                switch (from)
                {
                    case CelSource.Nearest or CelSource.Xbrz or CelSource.PixelTracer or CelSource.Coverage or CelSource.Depixelize:
                        source = CostumeTracing.Upscale(argb, surface.Width, surface.Height, from, scale, options);
                        break;
                    case CelSource.Esrgan or CelSource.Cugan or CelSource.Waifu2x or CelSource.Onnx:
                        source = upscaled[cel];
                        break;
                    case CelSource.Mod:
                        string file = Path.Combine(fromText, folder, $"cel_{cel:D3}.png");
                        if (!File.Exists(file)) { Console.WriteLine($"{cel,-8}no {file}"); continue; }
                        var picture = PngReader.Load(file);
                        if (picture.Width != bw || picture.Height != bh)
                        {
                            Console.WriteLine($"{cel,-8}{file} is {picture.Width}x{picture.Height}, not the cel's {surface.Width}x{surface.Height} at {scale}×");
                            continue;
                        }
                        (source, sourcePng) = (picture.ToArgb(), File.ReadAllBytes(file));
                        break;
                }
                var svg = useCache ? costume.TraceCached(surface, source, scale, options).Svg : costume.Trace(surface, source, scale, options);
                string text = costume.Write(svg, scale);
                double ms = traceTime.Elapsed.TotalMilliseconds;
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);

                // The same cel as a PNG at the scale: the picture traced from, or traced by PixelTracer.
                var big = svgOnly ? null : source ?? PixelTracer.Scale(argb, surface.Width, surface.Height, scale);
                var png = svgOnly ? [] : sourcePng ?? Png(big, bw, bh);

                // Back down to game pixels as the loader does, against the game's.
                var (differ, count) = costume.Compare(svg, surface);
                int edgeOff = costume.CompareSilhouette(svg, surface);
                double drift = costume.Drift(svg, surface);
                drifts.Add(drift);
                svgBytes += bytes.Length;
                pngBytes += png.Length;
                svgDeflate.Write(bytes);
                pngDeflate.Write(png);
                svgAll += Deflated(bytes);
                if (!svgOnly) pngAll += Deflated(png);
                traced++;
                off += differ;
                silhouetteOff += edgeOff;
                opaque += count;
                string widthText = "";
                if (widths)
                {
                    // The ink lines' widths as drawn, beside the game's own.
                    var mine = costume.LineWidths(svg, surface, options);
                    var game = costume.LineWidths(surface, options);
                    var (wm, wi, wd) = LineArt.Spread(mine);
                    var (gm, gi, gd) = LineArt.Spread(game);
                    if (!double.IsNaN(wm)) celWidths.Add(wm);
                    allWidths.AddRange(mine);
                    gameWidths.AddRange(game);
                    widthText = $"{wm,7:0.00}{wi,7:0.00}{wd,8:0.00}{gm,8:0.00}{gi,7:0.00}{gd,8:0.00}";
                }
                Console.WriteLine($"{cel,-8}{$"{surface.Width}x{surface.Height}",9}{svg.Fills.Count,6}{bytes.Length,8}{png.Length,9}{differ,8}{edgeOff,7}{drift,7:0.000}{ms,9:0.0}{widthText}");
                if (dir != null)
                {
                    File.WriteAllText(Path.Combine(dir, $"cel_{cel:D3}.svg"), text);
                    if (writePng) File.WriteAllBytes(Path.Combine(dir, $"cel_{cel:D3}.png"), png);
                }
                if (bench && !svgOnly) benchCels.Add((cel, svg, big, bw, bh));
                if (renderDir != null) Render(Path.Combine(renderDir, $"cel_{cel:D3}.png"), svg, argb, surface.Width, surface.Height, scale);
            }
        if (traced == 0) { Console.WriteLine("no cels to trace"); return 1; }
        svgDeflated = svgZip.Length;
        pngDeflated = pngZip.Length;
        Console.WriteLine();
        if (svgOnly) Console.WriteLine($"{traced} cels: SVG {svgBytes:N0} B ({svgAll:N0} B deflated one by one, {svgDeflated:N0} B as one stream)");
        else Console.WriteLine($"{traced} cels: SVG {svgBytes:N0} B ({svgAll:N0} B deflated one by one, {svgDeflated:N0} B as one stream); " +
                          $"{scale}× PNG {pngBytes:N0} B ({pngAll:N0} B deflated one by one): the SVGs are {100.0 * svgBytes / pngBytes:0}% of the PNGs raw, " +
                          $"{100.0 * svgAll / pngAll:0}% deflated");
        Console.WriteLine($"back down to game pixels: {off} of {opaque} cel pixels differ ({100.0 * off / Math.Max(1, opaque):0.00}%); {silhouetteOff} in or out of the silhouette ({100.0 * silhouetteOff / Math.Max(1, opaque):0.00}%)");
        double mean = drifts.Average(), sd = Math.Sqrt(drifts.Average(x => (x - mean) * (x - mean)));
        Console.WriteLine($"outline drift: mean {mean:0.000} px, sd {sd:0.000}, {drifts.Min():0.000}–{drifts.Max():0.000} px");
        if (widths && celWidths.Count > 0)
        {
            var (am, ai, ad) = LineArt.Spread(allWidths);
            var (gm, gi, gd) = LineArt.Spread(gameWidths);
            double cm = celWidths.Average(), csd = Math.Sqrt(celWidths.Average(x => (x - cm) * (x - cm)));
            double step = celWidths.Count < 2 ? 0 : celWidths.Zip(celWidths.Skip(1), (x, y) => Math.Abs(y - x)).Average();
            Console.WriteLine($"line width: median {am:0.00} px, quartiles {ai:0.00} apart, 10th–90th centiles {ad:0.00} apart; the game's pixels {gm:0.00} px, {gi:0.00} and {gd:0.00} apart");
            Console.WriteLine($"line width frame to frame: each cel's median {celWidths.Min():0.00}–{celWidths.Max():0.00} px, sd {csd:0.000}, mean change from one cel to the next {step:0.000} px");
        }
        if (dir != null) Console.WriteLine($"wrote {traced} SVGs{(writePng ? " and PNGs" : "")} to {dir}");
        if (bench && svgOnly) Console.WriteLine("--bench needs the PNGs --svg-only leaves out");
        else if (bench) Bench(benchCels, scale);
        return 0;
    }

    private const string Usage = "trace COSTUME [ANIM…] [--cels N,N…] [--merge N] [--clip] [--no-thin-shadow] [--supersample] [--ink] [--ink-dark 0-1] [--ink-join PX] [--ink-smooth PX] [--ink-by-width] [--ink-widest PX] [--clean-up PX] [--corner-angle DEG] [--absorb] [--absorb-area PX²] [--absorb-mix LEVELS] [--detail-size PX] [--detail-keep 0-1] [--outline] [--outline-width PX] [--line-art] [--line-width PX] [--tracer mmucs|vtracer] [--vt-mode spline|polygon|pixel] [--vt-speckle PX] [--vt-simplify PX] [--widths] [--render DIR] [--from xbrz|trace|coverage|depixel|nearest|esrgan|cugan|waifu2x|onnx|MOD] [--model NAME] [--prepass nearest|soft|xbrz|trace|coverage|depixel[:N]] [--pin] [--pin-size PX] [--flat|--bleed] [--tolerance PX] [--contour] [--smooth PX] [--blend LEVELS] [--ramp-width N] [--cached] [--out MOD] [--scale N] [--png] [--svg-only] [--bench]";

    private static byte[] Png(uint[] argb, int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            uint c = argb[i];
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24));
        }
        using var ms = new MemoryStream();
        PngWriter.Write(ms, w, h, rgba);
        return ms.ToArray();
    }

    /// <summary>The game's pixels at the scale beside the SVG drawn by Skia (antialiased, as the game window draws it), on grey, to a PNG.</summary>
    private static void Render(string file, SvgCel svg, uint[] argb, int w, int h, int scale)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file)));
        int bw = w * scale, bh = h * scale;
        using var bitmap = new SKBitmap(bw * 2 + scale, bh);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0xFFB0B0B0));
            var big = CostumeTracing.Repeat(argb, w, h, scale);
            var rgba = new byte[big.Length * 4];
            for (int i = 0; i < big.Length; i++)
                (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(big[i] >> 16), (byte)(big[i] >> 8), (byte)big[i], (byte)(big[i] >> 24));
            using var image = SKImage.FromPixelCopy(new SKImageInfo(bw, bh, SKColorType.Rgba8888, SKAlphaType.Unpremul), rgba, bw * 4);
            canvas.DrawImage(image, 0, 0);
            new SvgCelArt(svg, scale).Draw(canvas, SKMatrix.CreateTranslation(bw + scale, 0));
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(file, data.ToArray());
    }

    private static long Deflated(byte[] bytes)
    {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(bytes);
        return ms.Length;
    }


    /// <summary>Times drawing each cel's SVG (paths filled in its colours) and its PNG (an image, mipmapped small) at a few sizes.</summary>
    private static void Bench(List<(int Cel, SvgCel Svg, uint[] Png, int W, int H)> cels, int scale)
    {
        var arts = cels.Select(c =>
        {
            var rgba = new byte[c.W * c.H * 4];
            for (int i = 0; i < c.Png.Length; i++)
            {
                uint p = c.Png[i];
                (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(p >> 16), (byte)(p >> 8), (byte)p, (byte)(p >> 24));
            }
            var image = SKImage.FromPixelCopy(new SKImageInfo(c.W, c.H, SKColorType.Rgba8888, SKAlphaType.Unpremul), rgba, c.W * 4);
            return (Svg: new SvgCelArt(c.Svg, scale), Png: new ImageCelArt(image));
        }).ToList();
        var colours = new SKColor[256];
        for (int i = 0; i < 256; i++) colours[i] = new SKColor((byte)i, (byte)(255 - i), (byte)(i * 7));
        Console.WriteLine();
        Console.WriteLine($"drawing the {arts.Count} cels once each (CPU raster canvas), µs a cel:");
        Console.WriteLine($"{"shown at",-22}{"SVG",8}{"PNG",8}");
        // Shown at a quarter of game size (Guybrush on the map), game size, 2×, and 4× (a 4K screen's game view).
        foreach (float shown in new[] { 0.25f, 1f, 2f, 4f })
        {
            int maxW = (int)Math.Ceiling(cels.Max(c => c.W) / (float)scale * shown) + 2, maxH = (int)Math.Ceiling(cels.Max(c => c.H) / (float)scale * shown) + 2;
            using var bitmap = new SKBitmap(maxW, maxH);
            using var canvas = new SKCanvas(bitmap);
            var matrix = SKMatrix.CreateScale(shown / scale, shown / scale);
            double Time(Action<CelArtPair> draw)
            {
                int rounds = 0;
                var sw = Stopwatch.StartNew();
                do
                {
                    foreach (var art in arts) draw(new CelArtPair(art.Svg, art.Png));
                    rounds++;
                } while (sw.ElapsedMilliseconds < 400);
                canvas.Flush();
                return sw.Elapsed.TotalMilliseconds * 1000 / (rounds * arts.Count);
            }
            foreach (var art in arts) { art.Svg.DrawFills(canvas, matrix, i => colours[i & 0xFF]); art.Png.Draw(canvas, matrix); } // warm up
            double svg = Time(p => p.Svg.DrawFills(canvas, matrix, i => colours[i & 0xFF]));
            double png = Time(p => p.Png.Draw(canvas, matrix));
            Console.WriteLine($"{$"{shown}× game pixels",-22}{svg,8:0.0}{png,8:0.0}");
        }
    }

    private readonly record struct CelArtPair(SvgCelArt Svg, ImageCelArt Png);
}
