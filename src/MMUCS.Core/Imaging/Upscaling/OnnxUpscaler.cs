using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MMUCS.Core.Imaging.Upscaling;

/// <summary>
/// ONNX upscaling models (exported from PyTorch: RealPLKSR, DAT, SPAN and the like, which have no ncnn build) run by MMUCS
/// itself with ONNX Runtime: on the GPU through DirectML on Windows, else on the CPU. There's no program: its "program" is a
/// model file, and the models are the .onnx files in that file's folder (<see cref="NeuralUpscaler.InstallFolder"/> once
/// installed). Install fetches <see cref="Default"/>.
/// </summary>
/// <remarks>
/// A model exported with a fixed input size (dysample's can't be exported otherwise) is run on tiles of that size; one
/// that takes any size is run on <see cref="DefaultTile"/>-pixel tiles. Tiles overlap by <see cref="Overlap"/> pixels a
/// side, and only each tile's middle is kept, so the seams don't show; past the picture's edge a tile repeats its edge
/// pixels. A model's scale is in its name (4x…, …_x2), else 4; a model that gives another is refused.
/// </remarks>
internal sealed class OnnxUpscaler : NeuralUpscaler
{
    /// <summary>The model Install fetches: Philip Hofmann's RealPLKSR (dysample) for anime, trained on HFA2k (CC-BY-4.0).</summary>
    internal static readonly ExtraModel Default = new("4xHFA2k_ludvae_realplksr_dysample", "anime, RealPLKSR (dysample), by Philip Hofmann", "29 MB",
        "https://github.com/Phhofm/models/releases/download/4xHFA2k_ludvae_realplksr_dysample/4xHFA2k_ludvae_realplksr_dysample_256_fp32_fullyoptimized");

    /// <summary>The tile size for a model that takes any size.</summary>
    internal const int DefaultTile = 256;

    /// <summary>How far tiles overlap on each side, in the picture's pixels.</summary>
    internal const int Overlap = 16;

    public override string Title => "ONNX";
    public override string Release => Default.Name;
    public override string DownloadSize => $"about {Default.Size}";
    protected override string Program => "onnx";
    protected override string FolderName => "onnx";
    public override string ProgramName => "*.onnx";
    public override string ProgramDescription => "a .onnx model; the others in its folder come with it";

    public override string InstallNote =>
        $"Not installed. Install fetches {Default.Name} ({Default.Size}, Philip Hofmann's, CC-BY-4.0, from its GitHub release) into {InstallFolder}. " +
        "MMUCS runs .onnx models itself, on the GPU through DirectML on Windows, else on the CPU; put other models (4x… or …_x2 in their names) beside it.";

    protected override Uri Download(string platform) => new(Default.Url + ".onnx");

    protected override IReadOnlyList<string> ModelFiles => [".onnx"];

    public override IReadOnlyList<ExtraModel> ExtraModels { get; } = [Default];

    protected override string ExtraModelsFolder(string program) => program == null ? null : FolderOf(program);

    /// <summary><paramref name="chosen"/> when it's a file, else the first model in <see cref="NeuralUpscaler.InstallFolder"/>; null when there's none.</summary>
    public override string Find(string chosen = null)
    {
        if (!string.IsNullOrWhiteSpace(chosen) && File.Exists(chosen)) return chosen;
        return Directory.Exists(InstallFolder) ? Directory.EnumerateFiles(InstallFolder, "*.onnx").Order(StringComparer.Ordinal).FirstOrDefault() : null;
    }

    /// <summary>Fetches <see cref="Default"/> into <see cref="NeuralUpscaler.InstallFolder"/>; returns it.</summary>
    public override async Task<string> InstallAsync(HttpClient http, IProgress<(long Done, long? Total)> progress = null, CancellationToken cancel = default)
    {
        Directory.CreateDirectory(InstallFolder);
        string file = Path.Combine(InstallFolder, Default.Name + ".onnx");
        await InstallModelAsync(http, file, Default, progress, cancel);
        return file;
    }

    /// <summary>The .onnx files beside <paramref name="program"/>, each at the scale its name gives.</summary>
    public override List<UpscaleModel> Models(string program)
    {
        if (program == null) return [];
        string dir = FolderOf(program);
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.EnumerateFiles(dir, "*.onnx").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal)
                            .Select(name => new UpscaleModel(name, [ScaleOf(name)]))];
    }

    /// <summary>A model's scale from its name: "4x…", "…_x2", "…-2x"; 4 when it says none.</summary>
    internal static int ScaleOf(string name)
    {
        var m = Regex.Match(name, @"(?:^|[^a-z0-9])(\d)x(?:[^a-z0-9]|$)|^(\d)x|(?:^|[^a-z0-9])x(\d)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase);
        if (!m.Success) return 4;
        string digit = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
        return int.Parse(digit) is int s && s >= 1 ? s : 4;
    }

    private static string ModelFile(string program, string model) => Path.Combine(FolderOf(program), model + ".onnx");

    protected override string ModelStamp(string program, string model) =>
        File.Exists(ModelFile(program, model)) ? new FileInfo(ModelFile(program, model)).Length.ToString() : "";

    protected override IEnumerable<string> ModelArguments(string program, string model, int scale) => [];

    protected override void RunFolder(string program, string input, string output, string model, int scale, CancellationToken cancel)
    {
        string file = ModelFile(program, model);
        if (!File.Exists(file)) throw new IOException($"ONNX has no model {model} in {FolderOf(program)}");
        var runner = Runner.For(file);
        foreach (string png in Directory.EnumerateFiles(input, "*.png").Order(StringComparer.Ordinal))
        {
            cancel.ThrowIfCancellationRequested();
            var picture = PngReader.Load(png);
            var upscaled = runner.Upscale(picture.ToArgb(), picture.Width, picture.Height, scale, cancel);
            using var stream = File.Create(Path.Combine(output, Path.GetFileName(png)));
            var rgba = new byte[upscaled.Length * 4];
            for (int i = 0; i < upscaled.Length; i++)
            {
                uint c = upscaled[i];
                (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c, 255);
            }
            PngWriter.WriteRgb(stream, picture.Width * scale, picture.Height * scale, rgba);
        }
    }

    /// <summary>
    /// The tiles <see cref="Runner"/> cuts a <paramref name="width"/>×<paramref name="height"/> picture into: each one's
    /// corner in the picture (it starts <paramref name="overlap"/> before the part it keeps) and the part it keeps.
    /// </summary>
    internal static IEnumerable<(int X, int Y, int KeepX, int KeepY, int KeepWidth, int KeepHeight)> Tiles(int width, int height, int tileWidth, int tileHeight, int overlap)
    {
        int coreW = tileWidth - 2 * overlap, coreH = tileHeight - 2 * overlap;
        if (coreW < 1 || coreH < 1) throw new ArgumentException($"a {tileWidth}×{tileHeight} tile is too small for a {overlap}-pixel overlap");
        for (int y = 0; y < height; y += coreH)
            for (int x = 0; x < width; x += coreW)
                yield return (x - overlap, y - overlap, x, y, Math.Min(coreW, width - x), Math.Min(coreH, height - y));
    }

    /// <summary>
    /// One model loaded into ONNX Runtime. Each model is kept loaded once used (a preview may still be running one while
    /// an export starts another, so none is closed under it).
    /// </summary>
    internal sealed class Runner
    {
        private static readonly object Gate = new();
        private static readonly Dictionary<string, Runner> Loaded = [];

        private readonly InferenceSession _session;
        private readonly string _input;
        private readonly bool _half;
        private readonly int _tileW, _tileH;

        /// <summary>Whether it runs on the GPU (DirectML) rather than the CPU.</summary>
        public bool OnGpu { get; }

        private Runner(string file)
        {
            (_session, OnGpu) = Open(file);
            var (name, meta) = _session.InputMetadata.First();
            _input = name;
            _half = meta.ElementType == typeof(Float16);
            if (!_half && meta.ElementType != typeof(float)) throw new InvalidDataException($"{Path.GetFileName(file)} takes {meta.ElementType.Name}, not floats");
            var dims = meta.Dimensions;
            if (dims.Length != 4 || dims[1] is not (3 or -1)) throw new InvalidDataException($"{Path.GetFileName(file)} takes [{string.Join(", ", dims)}], not an RGB picture");
            (_tileW, _tileH) = (dims[3] > 0 ? dims[3] : DefaultTile, dims[2] > 0 ? dims[2] : DefaultTile);
        }

        private static (InferenceSession, bool) Open(string file)
        {
            if (OperatingSystem.IsWindows())
                try
                {
                    var gpu = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
                    gpu.AppendExecutionProvider_DML(0);
                    return (new InferenceSession(file, gpu), true);
                }
                catch (Exception ex) when (ex is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException) { }
            return (new InferenceSession(file, new SessionOptions()), false);
        }

        /// <summary>The model in <paramref name="file"/>, loaded (or the one already loaded when it's the same file, unchanged).</summary>
        public static Runner For(string file)
        {
            var info = new FileInfo(file);
            string key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            lock (Gate)
            {
                if (!Loaded.TryGetValue(key, out var runner)) Loaded[key] = runner = new Runner(file);
                return runner;
            }
        }

        /// <summary><paramref name="argb"/>'s colours (its alpha ignored) upscaled <paramref name="scale"/> times, opaque.</summary>
        public uint[] Upscale(uint[] argb, int width, int height, int scale, CancellationToken cancel = default)
        {
            int ow = width * scale;
            var result = new uint[ow * height * scale];
            int overlap = Math.Min(Overlap, (Math.Min(_tileW, _tileH) - 1) / 4);
            foreach (var t in Tiles(width, height, _tileW, _tileH, overlap))
            {
                cancel.ThrowIfCancellationRequested();
                var (rgb, tw, th) = RunTile(argb, width, height, t.X, t.Y, scale);
                for (int y = 0; y < t.KeepHeight * scale; y++)
                {
                    int from = ((t.KeepY - t.Y) * scale + y) * tw + (t.KeepX - t.X) * scale;
                    Array.Copy(rgb, from, result, (t.KeepY * scale + y) * ow + t.KeepX * scale, t.KeepWidth * scale);
                }
            }
            return result;
        }

        /// <summary>The model run on the tile at (<paramref name="x0"/>, <paramref name="y0"/>), edge pixels repeated past the picture; its pixels and size.</summary>
        private (uint[] Rgb, int Width, int Height) RunTile(uint[] argb, int width, int height, int x0, int y0, int scale)
        {
            int plane = _tileW * _tileH;
            var values = new float[3 * plane];
            for (int y = 0; y < _tileH; y++)
            {
                int sy = Math.Clamp(y0 + y, 0, height - 1);
                for (int x = 0; x < _tileW; x++)
                {
                    uint c = argb[sy * width + Math.Clamp(x0 + x, 0, width - 1)];
                    int i = y * _tileW + x;
                    values[i] = ((c >> 16) & 0xFF) / 255f;
                    values[plane + i] = ((c >> 8) & 0xFF) / 255f;
                    values[2 * plane + i] = (c & 0xFF) / 255f;
                }
            }
            int[] shape = [1, 3, _tileH, _tileW];
            NamedOnnxValue input = _half
                ? NamedOnnxValue.CreateFromTensor(_input, new DenseTensor<Float16>(values.Select(v => (Float16)v).ToArray(), shape))
                : NamedOnnxValue.CreateFromTensor(_input, new DenseTensor<float>(values, shape));
            using var outputs = _session.Run([input]);
            var output = outputs.First();
            float[] o;
            ReadOnlySpan<int> dims;
            if (_half)
            {
                var tensor = output.AsTensor<Float16>();
                o = [.. tensor.Select(v => (float)v)];
                dims = tensor.Dimensions;
            }
            else
            {
                var tensor = output.AsTensor<float>();
                o = tensor.ToArray();
                dims = tensor.Dimensions;
            }
            if (dims.Length != 4 || dims[1] != 3) throw new InvalidDataException($"the model gave [{string.Join(", ", dims.ToArray())}], not an RGB picture");
            int th = dims[2], tw = dims[3];
            if (tw != _tileW * scale || th != _tileH * scale)
                throw new InvalidDataException($"the model is ×{(double)tw / _tileW:0.##}, not ×{scale}");
            int outPlane = tw * th;
            var rgb = new uint[outPlane];
            static uint Byte(float v) => (uint)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);
            for (int i = 0; i < outPlane; i++)
                rgb[i] = 0xFF000000u | Byte(o[i]) << 16 | Byte(o[outPlane + i]) << 8 | Byte(o[2 * outPlane + i]);
            return (rgb, tw, th);
        }
    }
}
